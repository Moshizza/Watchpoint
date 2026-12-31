using System.Text.Json;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Simulator;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integration.Testing;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>
/// IHO-U-030: the connector conformance suite (INT-C-001…040) for C-SIM running in an isolated host. Every call goes through
/// the node-side proxy, the host link (a real local endpoint) and a host session in the test process, which runs the simulator
/// connector against the embedded site the suite drives. Skips are those of the simulator's own conformance run.
/// </summary>
public sealed class IsolatedSimulatorConformanceTests : ConnectorConformanceTests<IConnector>, IAsyncLifetime
{
    private EmbeddedSiteSimulator? _currentSim;
    private HostHarness? _harness;

    public async ValueTask InitializeAsync() => _harness = await HostHarness.StartAsync(_ => new SimulatorConnector(_currentSim?.Site));

    public async ValueTask DisposeAsync()
    {
        if (_harness is { } harness)
        {
            await harness.DisposeAsync();
        }
    }

    protected override IVendorSimulator CreateSimulator()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 5, Activity: SiteActivity.Calm);
        _currentSim = new EmbeddedSiteSimulator(settings);
        return _currentSim;
    }

    protected override IConnector CreateConnector()
    {
        return _harness!.Connector(HostHarness.Spec(package: "watchpoint.integration.simulator"));
    }

    protected override ConformanceOptions Options => new() { DoesNotPoll = "the simulated site sends its changes" };

    protected override Type ConnectorType => typeof(SimulatorConnector);

    protected override JsonElement CreateSettings(IVendorSimulator sim) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
    {
        ["mode"] = "embedded",
        ["profile"] = "custom",
        ["doors"] = 5,
        ["activity"] = "calm",
    });

    protected override IReadOnlyDictionary<string, string> CreateSecrets(IVendorSimulator sim) => new Dictionary<string, string>();

    public override async Task INT_C_003_TestAsync_unreachable_when_simulator_stopped()
    {
        // Embedded simulator cannot be unreachable unless mode is remote; skip with clear reason
        await Task.Yield();
        Xunit.Assert.Skip("Embedded simulator is always in-process and cannot be unreachable in embedded mode");
    }

    public override async Task INT_C_042_A_continuous_move_ends_at_its_limit_without_another_word()
    {
        // The camera is behind the host; that the limit passes the bridge is VID-U-028.
        await Task.Yield();
        Xunit.Assert.Skip("The view of the camera cannot be read through the proxy; the simulator's own run tests it");
    }

    public override async Task INT_C_007_Simulator_dropped_reports_disconnected_and_unknown_server_health()
    {
        // Embedded mode root server is always online; remote mode handles drop via WebSocket
        await Task.Yield();
        Xunit.Assert.Skip("DropConnection is only applicable to remote mode with separate process wpsim");
    }

    public override async Task INT_C_008_Reconnects_with_backoff_and_resyncs()
    {
        await Task.Yield();
        Xunit.Assert.Skip("Reconnection is only applicable to remote mode with separate process wpsim");
    }
}

/// <summary>The embedded simulator site as the conformance suite's vendor simulator (as in the simulator's own conformance run).</summary>
internal sealed class EmbeddedSiteSimulator : IVendorSimulator
{
    private readonly SimulatorSettings _settings;
    private readonly SimulatedSite _site;
    private long _requestCount;

    public SimulatedSite Site => _site;

    public EmbeddedSiteSimulator(SimulatorSettings settings)
    {
        _settings = settings;
        _site = new SimulatedSite(settings);
    }

    public ValueTask StartAsync(CancellationToken ct = default)
    {
        _site.ResumeActivity();
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken ct = default)
    {
        _site.PauseActivity();
        return ValueTask.CompletedTask;
    }

    public ValueTask DropConnectionAsync(CancellationToken ct = default)
    {
        _site.PauseActivity();
        return ValueTask.CompletedTask;
    }

    public ValueTask RestoreConnectionAsync(CancellationToken ct = default)
    {
        _site.ResumeActivity();
        return ValueTask.CompletedTask;
    }

    public ValueTask InjectStateChangeAsync(string nativeId, string propertyPath, object? value, CancellationToken ct = default)
    {
        _requestCount++;
        _site.EmitChange(nativeId, new Dictionary<string, object?> { [propertyPath] = value }, TimeProvider.System.GetUtcNow());
        return ValueTask.CompletedTask;
    }

    public ValueTask InjectEventAsync(string nativeId, string eventPath, IReadOnlyDictionary<string, object?>? payload = null, CancellationToken ct = default)
    {
        _requestCount++;
        _site.EmitEvent(nativeId, eventPath, payload ?? new Dictionary<string, object?>(), TimeProvider.System.GetUtcNow());
        return ValueTask.CompletedTask;
    }

    public void FailNextCommand(string? failureCategory = null, string? messageKey = null, IReadOnlyDictionary<string, object?>? messageArgs = null)
    {
        _site.FailureInjector.SetRules([new FailureRule("openable.open", FailureMode.Refuse, 1.0)]);
    }

    public void DelayNextCommand(TimeSpan delay)
    {
        _site.FailureInjector.SetRules([new FailureRule("openable.open", FailureMode.Timeout, 1.0)]);
    }

    public ValueTask RenameDeviceAsync(string nativeId, string newDisplayName, CancellationToken ct = default)
    {
        _site.RenameDevice(nativeId, newDisplayName);
        return ValueTask.CompletedTask;
    }

    public long GetRequestCount() => _requestCount;

    public void ResetRequestCount() => _requestCount = 0;

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}

