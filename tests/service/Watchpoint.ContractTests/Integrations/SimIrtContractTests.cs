using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Wpsim;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>C-SIM ↔ IRT through the integration contract (integration matrix §2.10).</summary>
[Trait("layer", "C")]
[Trait("spec", "C-SIM")]
public sealed class SimIrtContractTests(PostgresContainerFixture postgres)
{
    /// <summary>An empty scenario: the simulated site does nothing on its own, only what the test injects.</summary>
    private const string Quiet = """{ "loop": false, "steps": [] }""";

    private const string Door = "door-0001";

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
        manager.GetStatus(connection.Id).Counters.ObservationsAccepted.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task X_SIM_IRT_C_002_Remote_drop_and_resume_states_stale_then_fresh_and_catch_up_exactly_once()
    {
        await using var sim = await Wpsim.StartAsync(new SimulatorSettings(Doors: 3, Areas: 0, Inputs: 0, Outputs: 0, Analogs: 0, Scenario: Quiet));
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_SIM_IRT_C_002_Remote_drop_and_resume_states_stale_then_fresh_and_catch_up_exactly_once), Ct,
            new ContractNodeOptions { Seed = false });
        var connection = await ConnectRemoteAsync(node, sim);
        var door = DoorId(node, connection);
        var states = node.Get<IStateReader>();

        // One live event: the cursor moves past it.
        await sim.InjectEventAsync(Door, "doorPosition.forced");
        await Eventually.UntilAsync(async () => (await ForcedEventsAsync(node, door)) == 1, TestTimeouts.Container, "the live event in the log", ct: Ct);

        // The simulator stops answering and drops the socket: the server is unavailable, the door's state stale.
        await sim.PostAsync("/control/pause");
        await sim.PostAsync("/control/drop");
        await Eventually.UntilAsync(() => states.Get(door.Value).Value.ServerUnavailable, TestTimeouts.Container, "the door is stale (server unavailable)", ct: Ct);

        // Events happen while the connector is away.
        for (var i = 0; i < 5; i++)
        {
            await sim.InjectEventAsync(Door, "doorPosition.forced");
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
        await using var sim = await Wpsim.StartAsync(new SimulatorSettings(Doors: 3, Areas: 0, Inputs: 0, Outputs: 0, Analogs: 0, Scenario: Quiet));
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_SIM_IRT_C_003_Commands_with_simulator_failure_modes_map_to_results), Ct,
            new ContractNodeOptions { Seed = false });
        var connection = await ConnectRemoteAsync(node, sim);
        var registry = node.Get<IRegistryReader>();
        var device = registry.GetDevice(DoorId(node, connection)).Value;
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
        var embedded = await ConnectAsync(node, $$"""
            { "mode": "embedded", "doors": 3, "areas": 0, "inputs": 0, "outputs": 0, "analogs": 0, "seed": 7,
              "failures": [ { "command": "lockable.unlock", "mode": "error", "probability": 1.0 } ] }
            """);
        var embeddedDevice = registry.GetDevice(DoorId(node, embedded)).Value;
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

    private static Task<ConnectionId> ConnectRemoteAsync(ContractNode node, Wpsim sim) =>
        ConnectAsync(node, $$"""{ "mode": "remote", "url": "{{sim.SocketUrl}}" }""");

    private static async Task<ConnectionId> ConnectAsync(ContractNode node, string settingsJson)
    {
        using var settings = JsonDocument.Parse(settingsJson);
        var manager = node.Get<IConnectionManager>();
        var created = await manager.CreateAsync(new NewConnection(LocalizedName.Of("Simulator " + Guid.NewGuid().ToString("N")[..6]), PackageId.FromTrusted("watchpoint.integration.simulator"), null,
            "sim.server", settings.RootElement.Clone(), new Dictionary<string, string>(), node.Get<IRegistryReader>().Root(), AutoImport: true, StartNow: true), Builders.Context, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? null : created.Error.Code.Value + " " + created.Error.DeveloperDetail);
        await Eventually.UntilAsync(() => manager.GetStatus(created.Value).State == ConnectionState.Connected, TestTimeouts.Container,
            "the simulator connected", ct: Ct);
        (await manager.DescribeAndReconcileAsync(created.Value, Ct)).IsSuccess.ShouldBeTrue();
        await Eventually.UntilAsync(() => node.Get<IRegistryReader>().GetServersOfConnection(created.Value).Count > 0, TestTimeouts.Container, "imported", ct: Ct);
        return created.Value;
    }

    private static DeviceId DoorId(ContractNode node, ConnectionId connection)
    {
        var registry = node.Get<IRegistryReader>();
        return registry.GetServersOfConnection(connection)
            .Select(s => registry.FindDeviceByNativeId(s.Id, Door))
            .First(d => d.IsSuccess).Value.Id;
    }

    private static async Task<int> ForcedEventsAsync(ContractNode node, DeviceId door)
    {
        var types = node.Get<ILogRecordTypeRegistry>();
        return (await node.ReadLogAsync(Ct))
            .Count(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev == door && r.BodyAs<EventRecordBody>(types).Path == "doorPosition.forced");
    }

    /// <summary>A <c>wpsim</c> remote simulator in this process, on a free loopback port.</summary>
    private sealed class Wpsim : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http;

        private Wpsim(WebApplication app, Uri address)
        {
            _app = app;
            _http = new HttpClient { BaseAddress = address };
            SocketUrl = new UriBuilder(address) { Scheme = "ws", Path = "/sim" }.Uri.ToString();
        }

        public string SocketUrl { get; }

        public static async Task<Wpsim> StartAsync(SimulatorSettings settings)
        {
            var app = WpsimApp.Build(0, settings);
            await app.StartAsync(Ct);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return new Wpsim(app, new Uri(address));
        }

        public async Task PostAsync(string path, string? json = null)
        {
            using var content = json is null ? null : new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(new Uri(path, UriKind.Relative), content, Ct);
            response.EnsureSuccessStatusCode();
        }

        public Task InjectEventAsync(string device, string path) => PostAsync("/control/inject", $$"""{ "device": "{{device}}", "event": "{{path}}" }""");

        public Task FailuresAsync(string command, string mode) =>
            PostAsync("/control/failures", $$"""[ { "command": "{{command}}", "mode": "{{mode}}", "probability": 1.0 } ]""");

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }
}
