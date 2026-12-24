using System.Diagnostics;
using System.Text.Json;
using Shouldly;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.Loading;
using Watchpoint.Integrations.Testing;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>A real <c>Watchpoint.IntegrationHost</c> process loading the staged simulator package (IHO §3, §6).</summary>
public sealed class IsolatedHostProcessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IHO_I_001_Real_isolated_host_process_runs_the_simulator_and_states_reach_the_node()
    {
        await using var run = await RealHost.StartAsync(new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(30), ShutdownGrace = TimeSpan.FromSeconds(5) });
        var (connector, node, host) = (run.Connector, run.Node, run.Host);

        ConnectorFeatures.Has<IStateRefresh>(connector).ShouldBeTrue();
        var inventory = await connector.DescribeAsync(Ct);
        inventory.Devices.Count.ShouldBeGreaterThanOrEqualTo(3);

        await connector.StartAsync(Ct);
        await connector.RefreshAsync(RefreshScope.All, Ct);
        await WaitUntilAsync(() => node.Sink.Properties.Count > 0, TimeSpan.FromSeconds(20));

        node.Sink.Properties.Select(p => p.Device.NativeId).ShouldContain(id => inventory.Devices.Any(d => d.NativeId == id));
        await connector.StopAsync(Ct);

        var process = host.Process!;
        await run.Harness.Manager.ShutdownAsync(Ct);
        (await process.Exited.WaitAsync(TimeSpan.FromSeconds(30), Ct)).ShouldBe(0, "a host asked to shut down exits cleanly");
    }

    [Fact]
    public async Task IHO_I_002_Killed_host_is_restarted_and_its_connection_is_back_within_5_s_without_losing_acked_observations()
    {
        await using var run = await RealHost.StartAsync(new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(30), ShutdownGrace = TimeSpan.FromSeconds(5) });
        var (connector, node, host) = (run.Connector, run.Node, run.Host);
        await connector.StartAsync(Ct);
        await connector.RefreshAsync(RefreshScope.All, Ct);
        await WaitUntilAsync(() => node.Sink.Properties.Count > 0 && node.Health.Status == ConnectionStatus.Connected, TimeSpan.FromSeconds(20));
        var acked = node.Sink.Properties.ToList();
        var pid = host.ProcessId!.Value;

        var killedAt = Stopwatch.StartNew();
        using (var process = Process.GetProcessById(pid))
        {
            process.Kill();
        }

        await WaitUntilAsync(() => node.Health.History.Any(h => h.Reason?.Key == "hostRestarted"), TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => node.Health.History.SkipWhile(h => h.Reason?.Key != "hostRestarted").Any(h => h.Status == ConnectionStatus.Connected),
            TimeSpan.FromSeconds(5) - killedAt.Elapsed);
        killedAt.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "the connection is back within 5 s");
        host.ProcessId.ShouldNotBe(pid);
        host.Restarts.ShouldBe(1);
        host.Timeline.ShouldContain(e => e.Kind == "exited" && e.ExitCode != 0);

        node.Sink.Properties.Take(acked.Count).ShouldBe(acked, "observations acknowledged before the crash stay ingested");
        await connector.RefreshAsync(RefreshScope.All, Ct);
        await WaitUntilAsync(() => node.Sink.Properties.Count > acked.Count, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task IHO_I_003_Hung_host_is_detected_and_restarted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Freezing a process (SIGSTOP) is Unix only; the liveness check itself is IHO-U-019.");
        var options = new HostingOptions
        {
            ReadyTimeout = TimeSpan.FromSeconds(30),
            ShutdownGrace = TimeSpan.FromSeconds(5),
            StatusInterval = TimeSpan.FromSeconds(1),
            LivenessTimeout = TimeSpan.FromSeconds(3),
        };
        await using var run = await RealHost.StartAsync(options);
        var (connector, node, host) = (run.Connector, run.Node, run.Host);
        await connector.StartAsync(Ct);
        await WaitUntilAsync(() => node.Health.Status == ConnectionStatus.Connected, TimeSpan.FromSeconds(20));
        var pid = host.ProcessId!.Value;
        string Story() => $"host {host.State}: " + string.Join("; ", host.Timeline.Select(e => $"{e.At:HH:mm:ss.fff} {e.Kind} {e.Detail}"));

        // Every thread of the host stops, its heartbeat with them.
        using (var stop = Process.Start("kill", ["-STOP", pid.ToString(System.Globalization.CultureInfo.InvariantCulture)]))
        {
            await stop.WaitForExitAsync(Ct);
        }

        await WaitUntilAsync(() => host.Timeline.Any(e => e.Kind == "hung"), TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => host.State == HostState.Ready && host.ProcessId != pid, TimeSpan.FromSeconds(15), Story);
        await WaitUntilAsync(() => node.Health.History.SkipWhile(h => h.Reason?.Key != "hostRestarted").Any(h => h.Status == ConnectionStatus.Connected),
            TimeSpan.FromSeconds(15));
        Should.Throw<ArgumentException>(() => Process.GetProcessById(pid), "the hung process was killed");
    }

    [Fact]
    public async Task IHO_I_004_Host_going_over_its_memory_limit_is_ended_and_its_exit_says_so()
    {
        // 20 000 doors take far more than 48 MB once described: the limiter of the machine (Job Object, cgroup v2, else the managed
        // heap limit) ends the host, and the supervisor records why.
        await using var run = await RealHost.StartAsync(
            new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(30), ShutdownGrace = TimeSpan.FromSeconds(5) },
            doors: 20_000, limits: new HostResourceLimits(MemoryLimitMb: 48), initialized: false);
        var (connector, host) = (run.Connector, run.Host);
        host.Limits.MemoryLimitMb.ShouldBe(48);

        try
        {
            await connector.DescribeAsync(Ct);
            await connector.StartAsync(Ct);
            await connector.RefreshAsync(Integration.Abstractions.Model.RefreshScope.All, Ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !Ct.IsCancellationRequested)
        {
            // The host died under the call.
        }

        await WaitUntilAsync(() => host.Timeline.Any(e => e.Kind == "exited"), TimeSpan.FromSeconds(30));
        var exited = host.Timeline.First(e => e.Kind == "exited");
        exited.Detail.ShouldStartWith(ResourceLimiters.MemoryLimit, Case.Sensitive, string.Join(Environment.NewLine, exited.StderrTail));
        exited.ExitCode.ShouldNotBe(0);
    }

    [Fact]
    public async Task IHO_I_008_Service_stop_shuts_hosts_down_cleanly()
    {
        await using var run = await RealHost.StartAsync(new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(30), ShutdownGrace = TimeSpan.FromSeconds(10) });
        var (connector, node, host) = (run.Connector, run.Node, run.Host);
        await connector.StartAsync(Ct);
        await WaitUntilAsync(() => node.Health.Status == ConnectionStatus.Connected, TimeSpan.FromSeconds(20));
        var process = host.Process!;

        var stopping = Stopwatch.StartNew();
        await run.Harness.StopServerAsync(Ct);

        (await process.Exited.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBe(0, "the host stopped its connections and exited by itself");
        stopping.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "well before it would be killed");
        host.State.ShouldBe(HostState.Stopped);
        host.Timeline.Select(e => e.Kind).ShouldContain("stopped");
        host.Restarts.ShouldBe(0);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan within, Func<string>? describe = null)
    {
        var until = DateTimeOffset.UtcNow + within;
        while (!condition())
        {
            var now = DateTimeOffset.UtcNow;
            now.ShouldBeLessThan(until, now < until || describe is null ? "condition not met in time" : "condition not met in time: " + describe());
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, Ct);
        }
    }

    /// <summary>A node with a real host process running an initialized simulator connection.</summary>
    private sealed class RealHost : IAsyncDisposable
    {
        private readonly DirectoryInfo _root;
        private readonly TestKey _key;

        private RealHost(DirectoryInfo root, TestKey key, HostHarness harness, RemoteConnector connector, TestConnectorContext node)
        {
            (_root, _key, Harness, Connector, Node) = (root, key, harness, connector, node);
            Host = harness.Manager.Hosts.Single();
        }

        public HostHarness Harness { get; }

        public RemoteConnector Connector { get; }

        public TestConnectorContext Node { get; }

        public IsolatedHost Host { get; }

        public static async Task<RealHost> StartAsync(HostingOptions options, int doors = 3, HostResourceLimits? limits = null, bool initialized = true)
        {
            var root = Directory.CreateTempSubdirectory("wp-iho-real-");
            var key = new TestKey("test-key");
            var packageDir = SimulatorPackage.Stage(AppContext.BaseDirectory, Path.Combine(root.FullName, "simulator"), key);
            var limiter = ResourceLimiters.Select(ResourceLimiters.ForPlatform(options), NullLogger.Instance);
            var harness = await HostHarness.StartAsync(options: options, launcher: new ProcessHostLauncher(options, limiter));
            var settings = JsonSerializer.SerializeToElement(new { mode = "embedded", profile = "custom", doors, activity = "calm" });
            var spec = new IsolatedConnectorSpec(Guid.NewGuid(), SimulatorPackage.Id, "1.0.0", packageDir,
                "Watchpoint.Integration.Simulator::Watchpoint.Integration.Simulator.SimulatorConnector", settings, [], new HashSet<string>(StringComparer.Ordinal))
            {
                Limits = limits ?? HostResourceLimits.Default,
            };
            var connector = harness.Connector(spec);
            var node = HostHarness.Context(settings);
            var run = new RealHost(root, key, harness, connector, node);
            try
            {
                var result = await connector.InitializeAsync(node, Ct);
                if (initialized)
                {
                    result.IsSuccess.ShouldBeTrue(string.Join(Environment.NewLine, run.Host.Process?.StderrTail ?? []));
                }
            }
            catch (HostLinkException) when (!initialized)
            {
                // The host ended during initialization (what the test is after).
            }

            return run;
        }

        public async ValueTask DisposeAsync()
        {
            await Connector.DisposeAsync();
            await Harness.DisposeAsync();
            Node.Dispose();
            _key.Dispose();
            _root.Delete(recursive: true);
        }
    }
}
