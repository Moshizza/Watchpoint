using Npgsql;
using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Storage;

/// <summary>What the configuration database knows about the versions of the program (spec STO §6.3).</summary>
[Trait("layer", "I")]
[Trait("spec", "STO")]
public sealed class ProgramVersionTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task STO_I_023_The_database_knows_its_version_and_who_runs_on_it()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(STO_I_023_The_database_knows_its_version_and_who_runs_on_it), Ct);
        await using var node = new StorageNode(db.ConnectionString);
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        var store = node.Provider.CreateVersionStore(node.Database);
        var (a, b) = (new StorageProgram(Guid.NewGuid(), "a", new Version(1, 9, 0, 0)), new StorageProgram(Guid.NewGuid(), "b", new Version(1, 10, 0, 0)));

        var empty = await store.ReadAsync(a.Node, Ct);
        (empty.Database, empty.Running.Count).ShouldBe((null, 0));
        (await ScalarAsync(connection, "SELECT count(*) FROM pg_namespace WHERE nspname LIKE 'wp\\_%'")).ShouldBe(0L, "reading writes nothing");

        await store.EnterAsync(a, Ct);
        await store.EnterAsync(b, Ct);
        await store.EnterAsync(a, Ct);
        var seen = await store.ReadAsync(a.Node, Ct);
        (seen.Database, seen.Running.ShouldHaveSingleItem()).ShouldBe((b.Version, b));

        // As after a restore, or a node that lost its power: it does not count.
        await ScalarAsync(connection, "UPDATE wp_config.running_programs SET seen_at = now() - interval '4 minutes'");
        (await store.ReadAsync(a.Node, Ct)).Running.ShouldBeEmpty();
        (await store.BeatAsync(b, Ct)).ShouldBe(b.Version);
        (await store.ReadAsync(a.Node, Ct)).Running.ShouldBe([b]);
        await store.LeaveAsync(b.Node, Ct);
        (await store.ReadAsync(a.Node, Ct)).Running.ShouldBeEmpty();
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }
}
