using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>C-SIM ↔ IRT through the integration contract (integration matrix §2.10).</summary>
[Trait("layer", "C")]
[Trait("spec", "C-SIM")]
public sealed class SimIrtContractTests(PostgresContainerFixture postgres)
{
    /// <summary>An empty scenario: the simulated site does nothing on its own, only what the test injects.</summary>
    private const string Quiet = """{ "loop": false, "steps": [] }""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_SIM_IRT_C_001_Embedded_simulator_connects_reconciles_and_states_flow()
    {
        // The dev seed creates an embedded simulator connection with auto-import.
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_SIM_IRT_C_001_Embedded_simulator_connects_reconciles_and_states_flow), Ct);
        var manager = node.Get<IConnectionManager>();
        var connection = manager.List().Single(c => c.PackageId.Value == "watchpoint.integration.simulator");
        await Eventually.UntilAsync(() => manager.GetStatus(connection.Id).State == ConnectionState.Connected, TestTimeouts.Container, "the simulator connected", ct: Ct);

        var registry = node.Get<IRegistryReader>();
        await Eventually.UntilAsync(() => registry.GetServersOfConnection(connection.Id).Count > 0, TestTimeouts.Container, "the inventory reconciled", ct: Ct);
        var servers = registry.GetServersOfConnection(connection.Id);
        var devices = registry.QueryDevices(new DeviceQuery(Servers: [.. servers.Select(s => s.Id)]), new Kernel.Paging.PageRequest(500)).Items;
        devices.Count.ShouldBeGreaterThan(20);

        // States flow: the doors get a position from the simulator through the pipeline into STA.
        var states = node.Get<IStateReader>();
        var doors = devices.Where(d => d.Type.Id.Value == "ac.door").ToList();
        doors.ShouldNotBeEmpty();
        await Eventually.UntilAsync(
            () => doors.All(d => states.Get(d.Id.Value) is { IsSuccess: true } s
                && s.Value.Properties.TryGetValue(PropertyPath.FromTrusted("doorPosition.position"), out var p) && p.Value is not null),
            TestTimeouts.Container, "every door has a position in STA", ct: Ct);
        doors.ShouldAllBe(d => !states.Get(d.Id.Value).Value.ServerUnavailable);

        // Counted once the ingest has returned: the states can be visible a moment before.
        await Eventually.UntilAsync(() => manager.GetStatus(connection.Id).Counters.ObservationsAccepted > 0, because: "accepted observations are counted", ct: Ct);
    }

    [Fact]
    public async Task X_SIM_IRT_C_002_Remote_drop_and_resume_states_stale_then_fresh_and_catch_up_exactly_once()
    {
        await using var sim = await Simulators.Wpsim.StartAsync(new SimulatorSettings(Doors: 3, Areas: 0, Inputs: 0, Outputs: 0, Analogs: 0, Scenario: Quiet));
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_SIM_IRT_C_002_Remote_drop_and_resume_states_stale_then_fresh_and_catch_up_exactly_once), Ct,
            new ContractNodeOptions { Seed = false });
        var connection = await Simulators.ConnectRemoteAsync(node, sim);
        var door = Simulators.DoorId(node, connection);
        var states = node.Get<IStateReader>();

        // One live event: the cursor moves past it.
        await sim.InjectEventAsync(Simulators.Door, "doorPosition.forced");
        await Eventually.UntilAsync(async () => (await ForcedEventsAsync(node, door)) == 1, TestTimeouts.Container, "the live event in the log", ct: Ct);

        // The simulator stops answering and drops the socket: the server is unavailable, the door's state stale.
        await sim.PostAsync("/control/pause");
        await sim.PostAsync("/control/drop");
        await Eventually.UntilAsync(() => states.Get(door.Value).Value.ServerUnavailable, TestTimeouts.Container, "the door is stale (server unavailable)", ct: Ct);

        // Events happen while the connector is away.
        for (var i = 0; i < 5; i++)
        {
            await sim.InjectEventAsync(Simulators.Door, "doorPosition.forced");
        }

        // The simulator answers again: the connector reconnects, catches up, and the state is fresh.
        await sim.PostAsync("/control/resume");
        await Eventually.UntilAsync(() => !states.Get(door.Value).Value.ServerUnavailable, TimeSpan.FromSeconds(60), "the door is fresh again", ct: Ct);
        await Eventually.UntilAsync(async () => (await ForcedEventsAsync(node, door)) >= 6, TestTimeouts.Container, "the missed events caught up", ct: Ct);

        // Exactly once: a little later, still six (no duplicate from catch-up overlapping live delivery).
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, Ct);
        var types = node.Get<ILogRecordTypeRegistry>();
        var events = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev == door).ToList();
        events.Count(r => r.BodyAs<EventRecordBody>(types).Path == "doorPosition.forced").ShouldBe(6,
            "door events (sequence, source time, path): " + string.Join(", ", events.Select(r => $"{r.Sequence} {r.Envelope.Src:O} {r.BodyAs<EventRecordBody>(types).Path}")));
    }

    [Fact]
    public async Task X_SIM_IRT_C_003_Commands_with_simulator_failure_modes_map_to_results()
    {
        await using var sim = await Simulators.Wpsim.StartAsync(new SimulatorSettings(Doors: 3, Areas: 0, Inputs: 0, Outputs: 0, Analogs: 0, Scenario: Quiet));
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_SIM_IRT_C_003_Commands_with_simulator_failure_modes_map_to_results), Ct,
            new ContractNodeOptions { Seed = false });
        var connection = await Simulators.ConnectRemoteAsync(node, sim);
        var registry = node.Get<IRegistryReader>();
        var device = registry.GetDevice(Simulators.DoorId(node, connection)).Value;
        var server = registry.GetServer(device.ServerId).Value;
        var handle = new DeviceHandle(new DeviceKey(server.NativeId, device.NativeId), device.Type.Id.Value, device.Type.Version.ToString(), device.Attributes, []);
        var channel = node.Get<IConnectionCommandChannel>();

        Task<ConnectorCommandResult> UnlockAsync(TimeSpan deadline) => channel.ExecuteAsync(connection,
            new ConnectorCommand(Guid.NewGuid(), handle, "lockable.unlock", new Dictionary<string, WpValue>(), DateTimeOffset.UtcNow + deadline, 1, CommandPriority.Normal), Ct).AsTask();

        // No failure: succeeded, and the device state follows.
        (await UnlockAsync(TimeSpan.FromSeconds(10))).Outcome.ShouldBe(CommandOutcome.Succeeded);

        await sim.FailuresAsync("lockable.unlock", "refuse");
        var refused = await UnlockAsync(TimeSpan.FromSeconds(10));
        refused.Outcome.ShouldBe(CommandOutcome.Failed);
        refused.Failure.ShouldBe(FailureCategory.RefusedBySystem);
        refused.Message!.Key.ShouldBe("errors.refused", "relative to the package bundle (INT §4); the engine's sim.errors.refused");

        await sim.FailuresAsync("lockable.unlock", "noEffect");
        (await UnlockAsync(TimeSpan.FromSeconds(10))).Outcome.ShouldBe(CommandOutcome.Succeeded, "noEffect answers succeeded (verification is CMD's)");

        // An unknown command is not supported.
        (await channel.ExecuteAsync(connection, new ConnectorCommand(Guid.NewGuid(), handle, "vendor.nothing", new Dictionary<string, WpValue>(),
            DateTimeOffset.UtcNow.AddSeconds(10), 1, CommandPriority.Normal), Ct)).Outcome.ShouldNotBe(CommandOutcome.Succeeded);

        // Last on this session: wpsim answers commands one at a time, and one that never answers holds the session.
        await sim.FailuresAsync("lockable.unlock", "timeout");
        var timedOut = await UnlockAsync(TimeSpan.FromSeconds(2));
        timedOut.Outcome.ShouldBe(CommandOutcome.Failed);
        timedOut.Failure.ShouldBe(FailureCategory.Timeout);

        // "error" makes the engine throw: a connector fault, which only the embedded mode surfaces (the wire protocol
        // has no error result, a remote error is a missing answer, i.e. the timeout above).
        var embedded = await Simulators.ConnectAsync(node, $$"""
            { "mode": "embedded", "doors": 3, "areas": 0, "inputs": 0, "outputs": 0, "analogs": 0, "seed": 7,
              "failures": [ { "command": "lockable.unlock", "mode": "error", "probability": 1.0 } ] }
            """);
        var embeddedDevice = registry.GetDevice(Simulators.DoorId(node, embedded)).Value;
        var embeddedServer = registry.GetServer(embeddedDevice.ServerId).Value;
        var faulted = await channel.ExecuteAsync(embedded, new ConnectorCommand(Guid.NewGuid(),
            new DeviceHandle(new DeviceKey(embeddedServer.NativeId, embeddedDevice.NativeId), embeddedDevice.Type.Id.Value, embeddedDevice.Type.Version.ToString(),
                embeddedDevice.Attributes, []),
            "lockable.unlock", new Dictionary<string, WpValue>(), DateTimeOffset.UtcNow.AddSeconds(10), 1, CommandPriority.Normal), Ct);
        faulted.Outcome.ShouldBe(CommandOutcome.Failed);
        faulted.Failure.ShouldBe(FailureCategory.InternalError);
        var isolated = node.Get<IConnectionManager>().Get(embedded).Value.HostMode == HostMode.Isolated;
        faulted.Message!.Key.ShouldBe(isolated ? "hostLink" : "connectorError", "a connector fault, reported by the isolated host's link or by the in-process runtime");
    }

    private static async Task<int> ForcedEventsAsync(ContractNode node, DeviceId door)
    {
        var types = node.Get<ILogRecordTypeRegistry>();
        return (await node.ReadLogAsync(Ct))
            .Count(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev == door && r.BodyAs<EventRecordBody>(types).Path == "doorPosition.forced");
    }
}
