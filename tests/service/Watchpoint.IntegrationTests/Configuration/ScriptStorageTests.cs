using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

/// <summary>What scripts keep, in the database (spec SCR §8).</summary>
[Trait("layer", "I")]
[Trait("spec", "SCR")]
public sealed class ScriptStorageTests(PostgresContainerFixture postgres) : ModuleConfigTestBase(postgres)
{
    [Fact]
    public async Task SCR_I_008_A_script_keeps_its_values_within_its_limit_also_when_it_writes_many_at_once_and_for_a_while_after_it_was_deleted()
    {
        await using var node = await StartAsync("scr008", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var storage = node.Services.GetRequiredService<IScriptStorage>();
        var script = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        Task<long> UsedAsync() => node.ScalarAsync<long>("SELECT bytes FROM wp_scripting.storage WHERE script_id = @s", Ct, ("s", script));
        Task<long> CountedAsync() => node.ScalarAsync<long>("SELECT coalesce(sum(bytes), 0)::bigint FROM wp_scripting.kv WHERE script_id = @s", Ct, ("s", script));

        // JSON comes back as it was, also what a jsonb column would refuse or order anew.
        const string odd = """{"z":1,"a":"\\u0000","a":1.50}""";
        (await storage.SetAsync(script, "odd", odd, Ct)).ShouldBeTrue();
        (await storage.GetAsync(script, "odd", Ct)).ShouldBe(odd);
        (await storage.GetAsync(other, "odd", Ct)).ShouldBeNull();

        // The order and the prefix are those of the bytes: % and _ stand for themselves.
        foreach (var key in new[] { "b", "B", "é", "a_1", "ab1", "a%", "a" })
        {
            (await storage.SetAsync(script, key, "1", Ct)).ShouldBeTrue();
        }

        (await storage.ListAsync(script, string.Empty, null, 100, Ct)).ShouldBe(["B", "a", "a%", "a_1", "ab1", "b", "odd", "é"]);
        (await storage.ListAsync(script, "a_", null, 100, Ct)).ShouldBe(["a_1"]);
        (await storage.ListAsync(script, "a", "a%", 1, Ct)).ShouldBe(["a_1"]);

        // 60 writers at once, of which 39 or so find room: nobody gets past the limit, and what is counted is what is there.
        var value = '"' + new string('x', (256 * 1024) - 2) + '"';
        var written = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => storage.SetAsync(script, "many" + i, value, Ct)));
        written.Count(w => w).ShouldBe(39);
        (await UsedAsync()).ShouldBe(await CountedAsync());
        (await UsedAsync()).ShouldBeLessThanOrEqualTo(ScriptStorage.MaxBytes);
        (await storage.SetAsync(other, "k", value, Ct)).ShouldBeTrue("another script has its own room");

        // What makes less of it is possible when it is full, and gives the room back.
        var full = Enumerable.Range(0, 60).First(i => written[i]);
        (await storage.SetAsync(script, "new", value, Ct)).ShouldBeFalse();
        (await storage.SetAsync(script, "many" + full, "1", Ct)).ShouldBeTrue();
        (await storage.SetAsync(script, "new", value, Ct)).ShouldBeTrue();
        await storage.DeleteAsync(script, "new", Ct);
        await storage.DeleteAsync(script, "new", Ct);
        (await storage.GetAsync(script, "new", Ct)).ShouldBeNull();
        (await UsedAsync()).ShouldBe(await CountedAsync());

        // A deleted script leaves it behind for 30 days; one that comes back in that time has it again.
        var store = node.Services.GetRequiredService<IScriptStore>();
        await WriteAsync(node, store, new ScriptWrite([Row(script, "doors", 1), Row(other, "other", 1)], []));
        await WriteAsync(node, store, new ScriptWrite([], [new ScriptRecord { Id = script, Version = 1 }, new ScriptRecord { Id = other, Version = 1 }]));
        await node.ScalarAsync<long>("WITH u AS (UPDATE wp_scripting.storage SET deleted_at = deleted_at - interval '29 days' RETURNING 1) SELECT count(*) FROM u", Ct);
        await WriteAsync(node, store, new ScriptWrite([Row(script, "doors", 1)], []));
        (await storage.GetAsync(script, "odd", Ct)).ShouldBe(odd);
        (await storage.GetAsync(other, "k", Ct)).ShouldNotBeNull();
        await node.ScalarAsync<long>("WITH u AS (UPDATE wp_scripting.storage SET deleted_at = deleted_at - interval '2 days' RETURNING 1) SELECT count(*) FROM u", Ct);
        await WriteAsync(node, store, new ScriptWrite([Row(script, "doors", 2)], [new ScriptRecord { Id = script, Version = 1 }]));
        (await storage.GetAsync(script, "odd", Ct)).ShouldBe(odd);
        (await storage.GetAsync(other, "k", Ct)).ShouldBeNull();
    }

    private static ScriptRecord Row(Guid id, string key, long version) => new() { Id = id, Key = key, Version = version, PublishedAt = DateTimeOffset.UtcNow };

    private static async Task WriteAsync(ConnectionNode node, IScriptStore store, ScriptWrite write)
    {
        await using var db = await node.Services.GetRequiredService<IDbContextFactory<ScriptingDbContext>>().CreateDbContextAsync(Ct);
        await db.Database.OpenConnectionAsync(Ct);
        var connection = db.Database.GetDbConnection();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await store.WriteAsync(write, connection, transaction, Ct);
        await transaction.CommitAsync(Ct);
    }
}
