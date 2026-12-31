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

        await store.SetAsync("automations", "gate", new TriggerState(first, []), Ct);
        (await store.GetAsync("automations", "gate", Ct)).ShouldNotBeNull().Fired.ShouldBeEmpty();
        await store.SetAsync("automations", "gate", new TriggerState(first, [new FiredRange(first, second)]), Ct);
        await store.SetAsync("automations", "gate", new TriggerState(third, [new FiredRange(third, third)]), Ct);

        var state = (await store.GetAsync("automations", "gate", Ct)).ShouldNotBeNull();
        state.HandledUpTo.ShouldBe(third);
        state.Fired.ShouldBe([new FiredRange(first, second), new FiredRange(third, third)]);
    }
}
