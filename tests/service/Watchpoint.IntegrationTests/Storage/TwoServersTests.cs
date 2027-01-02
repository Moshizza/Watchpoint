using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Storage;

/// <summary>A database with two servers (spec STO §7.8, CLU §11).</summary>
[Trait("layer", "I")]
[Trait("spec", "STO")]
public sealed class TwoServersTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task STO_I_028_A_node_does_not_read_from_a_server_with_an_older_timeline()
    {
        await using var servers = await TwoServers.StartAsync(Ct);
        await using var node = servers.Node();
        await node.Startup.MigrateAsync(Ct);
        await AddAsync(node, "before");

        // A context that lives longer than the primary.
        await using var old = await node.Contexts.CreateDbContextAsync(Ct);
        (await old.Widgets.CountAsync(Ct)).ShouldBe(1);

        // Nobody stops the first one: it answers as before, and takes a write that the newer one will never have.
        await servers.PromoteSecondAsync(Ct);
        await TwoServers.SqlAsync(servers.First, "SET synchronous_commit = local; INSERT INTO wp_testmod.widgets (id, name) VALUES (gen_random_uuid(), 'lost')", Ct);
        await TwoServers.SqlAsync(servers.Second, "INSERT INTO wp_testmod.widgets (id, name) VALUES (gen_random_uuid(), 'new')", Ct);

        await Eventually.UntilAsync(async () => (await NamesAsync(node)).Contains("new"), because: "the node has changed to the newer one", ct: Ct);
        for (var i = 0; i < 20; i++)
        {
            (await NamesAsync(node)).ShouldBe(["before", "new"]);
            await using var connection = await node.Connections.OpenConnectionAsync(StoreKind.Configuration, Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT string_agg(name, ' ' ORDER BY name) FROM wp_testmod.widgets";
            (await command.ExecuteScalarAsync(Ct)).ShouldBe("before new");
        }

        (await old.Widgets.Select(w => w.Name).Order().ToListAsync(Ct)).ShouldBe(["before", "new"]);

        // A node that starts now asks both before it takes one, also when the old one is the first in its settings.
        await using var next = servers.Node();
        (await NamesAsync(next)).ShouldBe(["before", "new"]);
    }

    [Fact]
    public async Task STO_I_029_With_two_servers_every_commit_waits_whatever_the_server_has_set()
    {
        await using var servers = await TwoServers.StartAsync(Ct);
        await using var node = servers.Node();
        for (var i = 0; i < 3; i++)
        {
            // The second and third time it comes from the pool.
            (await SettingAsync(node)).ShouldBe("on");
        }

        // With one server nothing changes.
        await using var alone = new StorageNode(servers.First);
        (await SettingAsync(alone)).ShouldBe("off");

        static async Task<object?> SettingAsync(StorageNode node)
        {
            await using var connection = await node.Connections.OpenConnectionAsync(StoreKind.Configuration, Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SHOW synchronous_commit";
            return await command.ExecuteScalarAsync(Ct);
        }
    }

    [Fact]
    public async Task CLU_I_016_Writes_go_on_after_a_change_of_primary_and_none_that_was_answered_is_missing()
    {
        await using var servers = await TwoServers.StartAsync(Ct);
        await using var node = servers.Node();
        await node.Startup.MigrateAsync(Ct);

        var answered = new ConcurrentQueue<(string Name, long At)>();
        var unanswered = new ConcurrentQueue<Exception>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
        {
            for (var n = 0; !stop.IsCancellationRequested; n++)
            {
                var name = $"{w}-{n}";
                try
                {
                    await (w % 2 == 0 ? AddAsync(node, name) : AddWithTheDriverAsync(node, name));
                    answered.Enqueue((name, Stopwatch.GetTimestamp()));
                }
                catch (Exception ex) when (Passes(ex))
                {
                    unanswered.Enqueue(ex);
                }
            }
        }, Ct)).ToArray();
        await Eventually.UntilAsync(() => answered.Count > 100, because: "the writers write", ct: Ct);

        // Every writer has a write on its way that hangs, and the first one never says that it is gone.
        var frozen = Stopwatch.GetTimestamp();
        await servers.FreezeFirstAsync(Ct);
        await Eventually.UntilAsync(async () => Passes(await Record.ExceptionAsync(() => NamesAsync(node))), TimeSpan.FromSeconds(30), "the node knows that nobody answers", ct: Ct);
        await servers.PromoteSecondAsync(Ct);

        // Each of the four, not only the quickest.
        await Eventually.UntilAsync(() => Enumerable.Range(0, 4).All(w => After(w) is not null), TimeSpan.FromSeconds(30), "all write again", ct: Ct);
        Enumerable.Range(0, 4).Select(w => Stopwatch.GetElapsedTime(frozen, After(w)!.Value)).ShouldAllBe(t => t < TimeSpan.FromSeconds(30));

        // The old one wakes up in the middle of it.
        await servers.WakeFirstAsync(Ct);
        await Eventually.UntilAsync(() => node.Logs.WithEventId(1242).Any(), because: "the node has met the old primary", ct: Ct);
        await stop.CancelAsync();
        await Task.WhenAll(writers);

        var stored = (await NamesAsync(node)).ToHashSet();
        answered.Where(a => !stored.Contains(a.Name)).ShouldBeEmpty();
        unanswered.ShouldNotBeEmpty();
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(", ", Enumerable.Range(0, 4).Select(w => Stopwatch.GetElapsedTime(frozen, After(w)!.Value).TotalSeconds)));

        long? After(int writer) => answered.Where(a => a.At > frozen + Stopwatch.Frequency && a.Name.StartsWith($"{writer}-", StringComparison.Ordinal)).Select(a => (long?)a.At).FirstOrDefault();
    }

    /// <summary>A failure of the database that passes. EF Core puts one of its own around it.</summary>
    private static bool Passes(Exception? ex) => ex is DbException { IsTransient: true } || (ex?.InnerException is { } inner && Passes(inner));

    private static async Task AddAsync(StorageNode node, string name)
    {
        await using var db = await node.Contexts.CreateDbContextAsync(Ct);
        db.Widgets.Add(new Widget { Id = Guid.NewGuid(), Name = name });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task AddWithTheDriverAsync(StorageNode node, string name)
    {
        await using var connection = await node.Connections.OpenConnectionAsync(StoreKind.Configuration, Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using var command = new NpgsqlCommand("INSERT INTO wp_testmod.widgets (id, name) VALUES (gen_random_uuid(), $1)", (NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = name });
        await command.ExecuteNonQueryAsync(Ct);
        await transaction.CommitConfirmedAsync(Ct);
    }

    private static async Task<List<string>> NamesAsync(StorageNode node)
    {
        await using var db = await node.Contexts.CreateDbContextAsync(Ct);
        return await db.Widgets.Select(w => w.Name).Order().ToListAsync(Ct);
    }
}
