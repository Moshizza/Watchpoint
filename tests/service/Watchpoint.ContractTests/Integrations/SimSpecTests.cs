using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>C-SIM's own spec tests (§11) that need the real integration runtime, registry and state (T1.17b):
/// SIM-I-001 here and SIM-I-005 in <see cref="SimLoadTests"/>. SIM-I-002…SIM-I-004 and the renumbered SIM-I-006 need only the connector and
/// <c>wpsim</c>, so they live in <c>Watchpoint.Integration.Simulator.Tests</c> instead.</summary>
[Trait("spec", "C-SIM")]
public sealed class SimSpecTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SIM_I_001_Embedded_connection_end_to_end_through_IRT()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(SIM_I_001_Embedded_connection_end_to_end_through_IRT), Ct,
            new ContractNodeOptions { Seed = false });
        var manager = node.Get<IConnectionManager>();
        var registry = node.Get<IRegistryReader>();

        var connection = await Simulators.ConnectAsync(node, """{ "mode": "embedded", "profile": "office", "seed": 1 }""");
        manager.GetStatus(connection).State.ShouldBe(ConnectionState.Connected);

        var servers = registry.GetServersOfConnection(connection);
        var devices = registry.QueryDevices(new DeviceQuery(Servers: [.. servers.Select(s => s.Id)]), new PageRequest(500)).Items;

        // Office profile (C-SIM §4): 20 doors + 20 readers + 2 areas + 10 zones, plus its IO (4 inputs + 4 outputs + 2 analogs).
        devices.Count(d => d.Type.Id.Value == "ac.door").ShouldBe(20);
        devices.Count(d => d.Type.Id.Value == "ac.reader").ShouldBe(20);
        devices.Count(d => d.Type.Id.Value == "intrusion.area").ShouldBe(2);
        devices.Count(d => d.Type.Id.Value == "intrusion.zone").ShouldBe(10);
        devices.Count(d => d.Type.Id.Value is "ac.door" or "ac.reader" or "intrusion.area" or "intrusion.zone").ShouldBe(52);
        devices.Count(d => d.Type.Id.Value is "generic.binary-input" or "generic.binary-output" or "generic.analog-input").ShouldBe(4 + 4 + 2);

        // States flow: every door gets a position from the simulator through the pipeline into STA.
        var states = node.Get<IStateReader>();
        var doors = devices.Where(d => d.Type.Id.Value == "ac.door").ToList();
        await Eventually.UntilAsync(
            () => doors.All(d => states.Get(d.Id.Value) is { IsSuccess: true } s
                && s.Value.Properties.TryGetValue(PropertyPath.FromTrusted("doorPosition.position"), out var p) && p.Value is not null),
            TestTimeouts.Container, "every door has a position in STA", ct: Ct);
        doors.ShouldAllBe(d => !states.Get(d.Id.Value).Value.ServerUnavailable);

        // Counted once the ingest has returned: the states can be visible a moment before.
        await Eventually.UntilAsync(() => manager.GetStatus(connection).Counters.ObservationsAccepted > 0, because: "accepted observations are counted", ct: Ct);
    }
}
