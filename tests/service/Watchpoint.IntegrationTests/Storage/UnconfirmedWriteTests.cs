using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.IntegrationTests.Audit;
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

    /// <summary>Who tries again finds its own row: it is there, but still on one server only.</summary>
    [Fact]
    public async Task STO_I_027_A_second_try_that_finds_its_row_is_done_only_when_the_second_server_has_it()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(UnconfirmedWriteTests), Ct);
        await using (var setup = new StorageNode(db.ConnectionString))
        {
            await setup.Startup.MigrateAsync(Ct);
        }

        await SqlAsync($"ALTER DATABASE \"{new NpgsqlConnectionStringBuilder(db.ConnectionString).Database}\" SET synchronous_commit = on");
        await using var node = new StorageNode(db.ConnectionString, ("Database:Databases:default:ExtraOptions", "Command Timeout=2"));
        var id = Guid.NewGuid();
        await WaitForAsync(db, "nobody");
        try
        {
            UnconfirmedWrite.Is(await Record.ExceptionAsync(StoreAsync)).ShouldBeTrue();

            // Nothing is written any more, and a commit that wrote nothing would not wait.
            UnconfirmedWrite.Is(await Record.ExceptionAsync(StoreAsync)).ShouldBeTrue();
            UnconfirmedWrite.Is(await Record.ExceptionAsync(StoreInTransactionAsync)).ShouldBeTrue();
            UnconfirmedWrite.Is(await Record.ExceptionAsync(StoreWithTheDriverAsync)).ShouldBeTrue();
            UnconfirmedWrite.Is(await Record.ExceptionAsync(LookAsync)).ShouldBeTrue();

            // "Another one stored it first": it was the own first try.
            UnconfirmedWrite.Is(await Record.ExceptionAsync(AddAsync)).ShouldBeTrue();

            // Who only reads does not wait.
            await using var reader = await node.Contexts.CreateDbContextAsync(Ct);
            (await reader.Widgets.CountAsync(Ct)).ShouldBe(1);
        }
        finally
        {
            await WaitForAsync(db, "");
        }

        await StoreAsync();
        await LookAsync();
        await Should.ThrowAsync<DbUpdateException>(AddAsync);

        async Task StoreAsync()
        {
            await using var context = await node.Contexts.CreateDbContextAsync(Ct);
            await context.Database.ExecuteSqlAsync($"INSERT INTO wp_testmod.widgets (id, name) VALUES ({id}, 'once') ON CONFLICT DO NOTHING", Ct);
        }

        async Task AddAsync()
        {
            await using var context = await node.Contexts.CreateDbContextAsync(Ct);
            context.Widgets.Add(new Widget { Id = id, Name = "once" });
            await context.SaveChangesAsync(Ct);
        }

        async Task StoreInTransactionAsync()
        {
            await using var context = await node.Contexts.CreateDbContextAsync(Ct);
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            await context.Database.ExecuteSqlAsync($"INSERT INTO wp_testmod.widgets (id, name) VALUES ({id}, 'once') ON CONFLICT DO NOTHING", Ct);
            await transaction.CommitAsync(Ct);
        }

        async Task StoreWithTheDriverAsync()
        {
            await using var connection = await node.Connections.OpenConnectionAsync(StoreKind.Configuration, Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO wp_testmod.widgets (id, name) VALUES (@id, 'once') ON CONFLICT DO NOTHING";
            command.Parameters.Add(new NpgsqlParameter("id", id));
            await command.ExecuteNonQueryAsync(Ct);
            await transaction.CommitConfirmedAsync(Ct);
        }

        async Task LookAsync()
        {
            await using var connection = await node.Connections.OpenConnectionAsync(StoreKind.Configuration, Ct);
            await UnconfirmedWrite.ConfirmEarlierAsync(connection, Ct);
        }
    }

    /// <summary>The writer asks the head of the chain whether its batch is there. On one server only it is not stored yet, and it is not written twice.</summary>
    [Fact]
    public async Task AUD_I_024_A_batch_that_only_one_server_has_is_written_once_and_is_stored_when_the_second_has_it()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(UnconfirmedWriteTests), Ct);
        await SqlAsync($"ALTER DATABASE \"{db.Name}\" SET synchronous_commit = on");
        var files = Path.Combine(Path.GetTempPath(), "wp-audit-it-" + Guid.NewGuid().ToString("N"));
        await using var node = await AuditNode.StartAsync(db.ConnectionString, files, s => s with { ChannelFullWait = TestTimeouts.Container * 4 });
        await node.Writer.WriteAsync(Entry("identity.signedIn"), Ct);

        Task written;
        await WaitForAsync(db, "nobody");
        try
        {
            written = node.Writer.WriteAsync(Entry("identity.signedOut"), Ct).AsTask();
            await WaitsAsync(db);
            await EndWaitingAsync(db);

            // The row is there, and the writer finds its hash at the head: it asks for the second server, and waits again.
            await WaitsAsync(db);
            (await CountAsync(db, "wp_audit.records")).ShouldBe(2);
            written.IsCompleted.ShouldBeFalse();
            await EndWaitingAsync(db);
            await WaitsAsync(db);
            written.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            await WaitForAsync(db, "");
        }

        await written;
        await node.Writer.WriteAsync(Entry("identity.signedIn"), Ct);
        (await CountAsync(db, "wp_audit.records")).ShouldBe(3);
        (await node.Verifier.VerifyAsync(node.Settings.ChainId, 1, null, Ct)).Valid.ShouldBeTrue();

        static AuditRecord Entry(string action) =>
            new(new AuditAction(action), AuditOutcome.Success, AuditActor.System("test"), [], null, null, AuditSeverity.Critical, null);
    }

    private static async Task<long> CountAsync(PostgresDatabase db, string table)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Ends the wait on the server, and looks that it is over.</summary>
    private async Task EndWaitingAsync(PostgresDatabase db)
    {
        await using var connection = new NpgsqlConnection(postgres.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"SELECT pg_cancel_backend(pid) FROM pg_stat_activity WHERE wait_event = 'SyncRep' AND application_name = 'watchpoint' AND datname = '{db.Name}'", connection);
        (await command.ExecuteScalarAsync(Ct)).ShouldBe(true);
        await Eventually.UntilAsync(async () => !await IsWaitingAsync(db), TestTimeouts.Container, "the wait is over", ct: Ct);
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
    private static Task WaitsAsync(PostgresDatabase db) => Eventually.UntilAsync(() => IsWaitingAsync(db), TestTimeouts.Container, "the commit waits", ct: Ct);

    private static async Task<bool> IsWaitingAsync(PostgresDatabase db)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE wait_event = 'SyncRep' AND application_name = 'watchpoint' AND datname = current_database()", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))! > 0;
    }

    private async Task SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(postgres.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
