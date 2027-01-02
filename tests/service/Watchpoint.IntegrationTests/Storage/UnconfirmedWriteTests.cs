using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Storage;

/// <summary>
/// A commit waits for a second database server that does not answer, and somebody gives up waiting (spec STO §7.7). The server of the tests gets the name of a
/// standby that does not exist. Only the database of the test waits for it: the others commit with <c>synchronous_commit=off</c> (PostgresContainerFixture).
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "STO")]
public sealed class UnconfirmedWriteTests(PostgresContainerFixture postgres)
{
    private static readonly Dictionary<string, Func<StorageNode, string, CancellationToken, Task>> _writes = new()
    {
        ["SaveChanges of one row"] = async (node, name, ct) =>
        {
            await using var db = await node.Contexts.CreateDbContextAsync(ct);
            db.Widgets.Add(new Widget { Id = Guid.NewGuid(), Name = name });
            await db.SaveChangesAsync(ct);
        },
        ["SaveChanges of several rows"] = async (node, name, ct) =>
        {
            await using var db = await node.Contexts.CreateDbContextAsync(ct);
            db.Widgets.AddRange(Enumerable.Range(0, 3).Select(_ => new Widget { Id = Guid.NewGuid(), Name = name }));
            await db.SaveChangesAsync(ct);
        },
        ["a transaction of EF Core"] = async (node, name, ct) =>
        {
            await using var db = await node.Contexts.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            db.Widgets.Add(new Widget { Id = Guid.NewGuid(), Name = name });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        },
        ["SQL through EF Core"] = async (node, name, ct) =>
        {
            await using var db = await node.Contexts.CreateDbContextAsync(ct);
            await db.Database.ExecuteSqlAsync($"INSERT INTO wp_testmod.widgets (id, name) VALUES ({Guid.NewGuid()}, {name})", ct);
        },
        ["SQL with an answer through EF Core"] = async (node, name, ct) =>
        {
            await using var db = await node.Contexts.CreateDbContextAsync(ct);
            await db.Database.SqlQuery<Guid>($"INSERT INTO wp_testmod.widgets (id, name) VALUES ({Guid.NewGuid()}, {name}) RETURNING id").ToListAsync(ct);
        },
        ["a transaction of the driver"] = async (node, name, ct) =>
        {
            await using var connection = await node.Connections.OpenConnectionAsync(StoreKind.Configuration, ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using var command = Insert(connection, name);
            command.Transaction = transaction;
            await command.ExecuteNonQueryAsync(ct);
            await transaction.CommitConfirmedAsync(ct);
        },
        ["a command of the driver"] = async (node, name, ct) =>
        {
            await using var connection = await node.Connections.OpenConnectionAsync(StoreKind.Configuration, ct);
            await using var command = (NpgsqlCommand)Insert(connection, name);
            await command.ExecuteConfirmedAsync(ct);
        },
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Writes => [.. _writes.Keys];

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task STO_I_026_A_write_that_only_one_server_has_is_never_told_as_done(string write)
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(UnconfirmedWriteTests), Ct);
        await using (var setup = new StorageNode(db.ConnectionString))
        {
            await setup.Startup.MigrateAsync(Ct);
        }

        await SqlAsync($"ALTER DATABASE \"{new NpgsqlConnectionStringBuilder(db.ConnectionString).Database}\" SET synchronous_commit = on");
        await using var node = new StorageNode(db.ConnectionString, ("Database:Databases:default:ExtraOptions", "Command Timeout=2"));
        await _writes[write](node, "confirmed", Ct); // nobody is waited for yet
        await WaitForAsync(db, "nobody");
        try
        {
            // The command timeout.
            UnconfirmedWrite.Is(await Should.ThrowAsync<Exception>(_writes[write](node, "timeout", Ct))).ShouldBeTrue();

            // Somebody does not want to wait any more, or a person ends the command on the server.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var cancelled = _writes[write](node, "token", stop.Token);
            await WaitsAsync(db);
            await stop.CancelAsync();
            UnconfirmedWrite.Is(await Record.ExceptionAsync(() => cancelled)).ShouldBeTrue();

            var ended = _writes[write](node, "ended", Ct);
            await WaitsAsync(db);
            await SqlAsync("SELECT pg_cancel_backend(pid) FROM pg_stat_activity WHERE wait_event = 'SyncRep' AND application_name = 'watchpoint'");
            UnconfirmedWrite.Is(await Should.ThrowAsync<Exception>(ended)).ShouldBeTrue();
        }
        finally
        {
            await WaitForAsync(db, "");
        }

        // The writes are there all the same, and the connections go on.
        await _writes[write](node, "after", Ct);
        await using var context = await node.Contexts.CreateDbContextAsync(Ct);
        (await context.Widgets.Select(w => w.Name).Distinct().Order().ToListAsync(Ct)).ShouldBe(["after", "confirmed", "ended", "timeout", "token"]);
    }

    private static DbCommand Insert(DbConnection connection, string name)
    {
        var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO wp_testmod.widgets (id, name) VALUES (gen_random_uuid(), @name)";
        command.Parameters.Add(new NpgsqlParameter("name", name));
        return command;
    }

    /// <summary>Names the server that commits wait for, and waits until the connections know it.</summary>
    private async Task WaitForAsync(PostgresDatabase db, string standby)
    {
        await SqlAsync($"ALTER SYSTEM SET synchronous_standby_names = '{standby}'");
        await SqlAsync("SELECT pg_reload_conf()");
        await Eventually.UntilAsync(async () =>
        {
            await using var connection = new NpgsqlConnection(db.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("SHOW synchronous_standby_names", connection);
            return (string?)await command.ExecuteScalarAsync(Ct) == standby;
        }, TestTimeouts.Container, "the server knows whom to wait for", ct: Ct);
    }

    /// <summary>Waits until a commit of the product waits. The background worker of TimescaleDB does so too.</summary>
    private static Task WaitsAsync(PostgresDatabase db) => Eventually.UntilAsync(async () =>
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE wait_event = 'SyncRep' AND application_name = 'watchpoint' AND datname = current_database()", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))! > 0;
    }, TestTimeouts.Container, "the commit waits", ct: Ct);

    private async Task SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(postgres.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
