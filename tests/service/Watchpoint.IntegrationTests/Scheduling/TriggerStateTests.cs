using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Scheduling;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Scheduling;

/// <summary>What the next node reads of the triggers that fired (spec SCH §5, §6).</summary>
[Trait("layer", "I")]
[Trait("spec", "SCH")]
public sealed class TriggerStateTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SCH_I_001_PostgreSQL_keeps_every_planned_time_that_fired_whichever_node_wrote_it()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "sch-i001", new NodeOptions([new SchedulingModule()], new Dictionary<string, string?>(), null), Ct);
        var store = node.Services.GetRequiredService<ITriggerStateStore>();
        var first = new DateTimeOffset(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
        var (second, third) = (first.AddDays(1), first.AddDays(2));

        await store.SetAsync("automations", "gate", new TriggerState(first, [], "cron"), Ct);
        (await store.GetAsync("automations", "gate", Ct)).ShouldNotBeNull().Fired.ShouldBeEmpty();
        await store.SetAsync("automations", "gate", new TriggerState(first, [new FiredRange(first, second)], "cron"), Ct);
        await store.SetAsync("automations", "gate", new TriggerState(third, [new FiredRange(third, third)], "cron"), Ct);

        var state = (await store.GetAsync("automations", "gate", Ct)).ShouldNotBeNull();
        state.HandledUpTo.ShouldBe(third);
        state.Fired.ShouldBe([new FiredRange(first, second), new FiredRange(third, third)]);
    }

    [Fact]
    public async Task SCH_I_002_The_migration_keeps_the_triggers_of_a_filled_database()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "sch-i002", new NodeOptions([new SchedulingModule()], new Dictionary<string, string?>(), null), Ct);
        await using var db = await node.Services.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(Ct);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261223000000_InitialScheduling", Ct);
        await db.Database.ExecuteSqlRawAsync("INSERT INTO wp_scheduling.trigger_state (owner, key, last_fired_at) VALUES ('automations', 'gate', '2026-01-05T08:00:00Z'), ('reports', 'week', '2026-01-01T00:00:00Z')", Ct);

        await migrator.MigrateAsync(null, Ct);

        var store = node.Services.GetRequiredService<ITriggerStateStore>();
        var last = new DateTimeOffset(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
        var state = (await store.GetAsync("automations", "gate", Ct)).ShouldNotBeNull();
        (state.HandledUpTo, state.Definition).ShouldBe((last, ""));
        state.Fired.ShouldHaveSingleItem().ShouldBe(new FiredRange(DateTimeOffset.MinValue, last), "all up to then is over");
        (await store.GetAsync("reports", "week", Ct)).ShouldNotBeNull();
        await store.SetAsync("automations", "gate", new TriggerState(last.AddDays(1), [new FiredRange(last.AddDays(1), last.AddDays(1))], "cron"), Ct);
        (await store.GetAsync("automations", "gate", Ct))!.Fired.Count.ShouldBe(2);
    }
}
