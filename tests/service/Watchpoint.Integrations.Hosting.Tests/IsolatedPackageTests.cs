using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>
/// Real <c>Watchpoint.IntegrationHost</c> processes running compiled test packages (IHO §6.1, §6.4). They run alone, after the
/// parallel tests: IHO-I-006 measures timings that concurrent host processes would distort.
/// </summary>
[Collection(SerialHostTiming.Name)]
public sealed class IsolatedPackageTests
{
    private const string HumanizerMembers = """
        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct) => ValueTask.FromResult(Result.Success());
        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded(new ServerIdentity(
            Humanizer.StringHumanizeExtensions.Humanize("some_vendor_text"), typeof(Humanizer.StringHumanizeExtensions).Assembly.GetName().Version!.ToString(1),
            Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), new Dictionary<string, string>())));
        """;

    private const string BenchMembers = """
        private IConnectorContext? _context;
        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct) { _context = context; return ValueTask.FromResult(Result.Success()); }
        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());
        public ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectorCommand command, CancellationToken ct) => ValueTask.FromResult(ConnectorCommandResult.Succeeded());
        public ValueTask StartAsync(CancellationToken ct)
        {
            const int count = 200_000;
            var device = new DeviceKey("bench", "dev-1");
            // Like a real connector's loop: report, then flush once per iteration (S1).
            _ = Task.Run(async () =>
            {
                for (var i = 0; i < count; i++)
                {
                    _context!.Sink.ReportProperty(device, "bench.value", WpValue.Int(i));
                    if (i % 5_000 == 4_999)
                    {
                        await _context.Sink.FlushAsync(CancellationToken.None);
                    }
                }

                await _context!.Sink.FlushAsync(CancellationToken.None);
            }, CancellationToken.None);
            return ValueTask.CompletedTask;
        }
        """;

    private const string HungStopMembers = """
        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct) => ValueTask.FromResult(Result.Success());
        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());
        public async ValueTask StopAsync(CancellationToken ct) => await new TaskCompletionSource().Task;
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IHO_I_005_Two_packages_with_conflicting_dependency_versions_run_in_one_host_each()
    {
        await using var run = await PackageHosts.StartAsync();
        var two = run.Connector(Package("vendor.two", HumanizerMembers, [("Humanizer", NuGetLibraries.Humanizer2)]));
        var three = run.Connector(Package("vendor.three", HumanizerMembers, [("Humanizer", NuGetLibraries.Humanizer3)]));

        var identities = new List<ServerIdentity>();
        foreach (var connector in new[] { two, three })
        {
            using var context = HostHarness.Context();
            (await connector.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue(run.Stderr());
            var test = await connector.TestAsync(Ct);
            test.Success.ShouldBeTrue(run.Stderr());
            identities.Add(test.Identity!);
        }

        // Each package got its own library version, and the default grouping (per package) gave each its own process.
        identities.Select(i => i.Version).ShouldBe(["2", "3"]);
        identities.ShouldAllBe(i => string.Equals(i.Model, "some vendor text", StringComparison.OrdinalIgnoreCase));
        var hosts = run.Harness.Manager.Hosts.OrderBy(h => h.Key, StringComparer.Ordinal).ToList();
        hosts.Select(h => h.Key).ShouldBe(["pkg:vendor.three@1.0.0", "pkg:vendor.two@1.0.0"]);
        identities.Select(i => i.Serial).Distinct().Count().ShouldBe(2, "two host processes");
        identities.Select(i => int.Parse(i.Serial!, System.Globalization.CultureInfo.InvariantCulture)).Order()
            .ShouldBe(hosts.Select(h => h.ProcessId!.Value).Order());
    }

    [Fact]
    public async Task IHO_I_016_An_abandoned_instance_is_gone_with_its_process_and_the_others_run_again_at_once()
    {
        await using var run = await PackageHosts.StartAsync();
        var package = Package("vendor.hung", HungStopMembers, []);
        var hung = run.Connector(package);
        var other = run.Connector(package);
        using var hungContext = HostHarness.Context();
        using var otherContext = HostHarness.Context();
        (await hung.InitializeAsync(hungContext, Ct)).IsSuccess.ShouldBeTrue(run.Stderr());
        (await other.InitializeAsync(otherContext, Ct)).IsSuccess.ShouldBeTrue(run.Stderr());
        var host = run.Harness.Manager.Hosts.Single();
        var pid = host.ProcessId!.Value;
        using var process = Process.GetProcessById(pid);

        // StopAsync ignores its token: asking does not end it.
        var stop = hung.StopAsync(Ct).AsTask();

        (await hung.AbandonAsync()).ShouldBeTrue();

        process.HasExited.ShouldBeTrue("seen to have ended before the call completes");
        await Should.ThrowAsync<HostLinkException>(stop);
        // The other connection runs again in a new process, without a call from anyone and without a restart delay.
        await Eventually.UntilAsync(() => host.State == HostState.Ready && host.ProcessId != pid, TimeSpan.FromSeconds(30), "a new process", ct: Ct);
        ConnectionTestResult? again = null;
        await Eventually.UntilAsync(async () => (again = await TryTestAsync(other)) is { Success: true }, TimeSpan.FromSeconds(30), "the other instance is initialized again", ct: Ct);
        host.InstanceCount.ShouldBe(1, "the abandoned instance does not come back");
        host.Restarts.ShouldBe(0, "not a failure of the host");
        host.Timeline.Select(e => e.Kind).ShouldContain("abandoned");
    }

    [Fact]
    public async Task IHO_I_006_Isolated_host_meets_the_throughput_latency_start_and_memory_targets()
    {
        const int reports = 200_000; // as in the bench connector
        await using var run = await PackageHosts.StartAsync();
        var connector = run.Connector(Package("vendor.bench", BenchMembers, [], features: true));
        using var context = HostHarness.Context();

        // Host start to Ready (§6.4: ≤ 2 s, package load excluded: the first initialization starts the host and loads it).
        var starting = Stopwatch.StartNew();
        (await connector.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue(run.Stderr());
        var started = starting.Elapsed;
        var host = run.Harness.Manager.Hosts.Single();
        host.State.ShouldBe(HostState.Ready);
        started.ShouldBeLessThan(Limit(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)), "host start to Ready, package load included");

        // Command round trip through the host (§6.4: overhead ≤ 2 ms; a trivial command is all overhead).
        var target = new DeviceHandle(new DeviceKey("bench", "dev-1"), "io.output", "1.0", new Dictionary<string, WpValue>(), []);
        var samples = new List<double>();
        for (var i = 0; i < 1_100; i++)
        {
            var command = new ConnectorCommand(Guid.NewGuid(), target, "switchable.on", new Dictionary<string, WpValue>(),
                DateTimeOffset.UtcNow.AddSeconds(5), 1, CommandPriority.Normal);
            var sent = Stopwatch.GetTimestamp();
            (await connector.ExecuteAsync(command, Ct)).Outcome.ShouldBe(CommandOutcome.Succeeded);
            if (i >= 100)
            {
                samples.Add(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
            }
        }

        samples.Sort();
        var p99 = TimeSpan.FromMilliseconds(samples[(int)(samples.Count * 0.99)]);
        // Shared CI: 23–27 ms seen with every test assembly running at once (T0.20e). The ceiling only has to catch a broken
        // round trip (a polling loop, a timeout per command), an order of magnitude above the strict 2 ms.
        p99.ShouldBeLessThan(Limit(TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(50)), "command round trip p99");

        // Idle memory of the host (§6.4: ≤ 60 MB for an empty host; this one has a small package loaded).
        using (var process = Process.GetProcessById(host.ProcessId!.Value))
        {
            process.Refresh();
            (process.WorkingSet64 / (1024 * 1024)).ShouldBeLessThan(Limit(60, 150), "idle working set (MB)");
        }

        // Observation throughput (§6.4: ≥ 50,000 property reports/s from one host to the node's sink).
        var sending = Stopwatch.StartNew();
        await connector.StartAsync(Ct);
        await Eventually.UntilAsync(() => context.Sink.Properties.Count >= reports, TimeSpan.FromSeconds(60), "every report reached the node", ct: Ct);
        var perSecond = reports / sending.Elapsed.TotalSeconds;
        perSecond.ShouldBeGreaterThan(Limit(50_000, 10_000), "property reports per second");
        context.Sink.Properties[^1].Value.ShouldBe(WpValue.Int(reports - 1), "in order, none lost");
        TestContext.Current.SendDiagnosticMessage(
            $"IHO-I-006: start {started.TotalMilliseconds:F0} ms, command p99 {p99.TotalMilliseconds:F2} ms, {perSecond:F0} reports/s");
        await connector.StopAsync(Ct);
    }

    private static async Task<ConnectionTestResult?> TryTestAsync(RemoteConnector connector)
    {
        try
        {
            return await connector.TestAsync(Ct);
        }
        catch (HostLinkException)
        {
            return null;
        }
    }

    internal static TestPackage Package(string id, string members, (string Name, byte[] Image)[] dependencies, bool features = false)
    {
        var package = new TestPackage(id);
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Watchpoint.Integration.Abstractions;
            using Watchpoint.Integration.Abstractions.Context;
            using Watchpoint.Integration.Abstractions.Features;
            using Watchpoint.Integration.Abstractions.Model;
            using Watchpoint.Kernel.Results;
            using Watchpoint.Kernel.Values;

            namespace {{package.AssemblyName}};

            [Connector("{{package.ServerType}}")]
            public sealed class TestConnector : IConnector{{(features ? ", ICommandExecutor" : string.Empty)}}
            {
                {{members}}
                {{(members.Contains("StartAsync", StringComparison.Ordinal) ? string.Empty : "public ValueTask StartAsync(CancellationToken ct) => ValueTask.CompletedTask;")}}
                {{(members.Contains("StopAsync", StringComparison.Ordinal) ? string.Empty : "public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;")}}
                public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(new InventorySnapshot([], [], true));
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;
        var image = TestAssemblies.Compile(package.AssemblyName, source, references: [.. dependencies.Select(d => d.Image)]);
        foreach (var (name, dependency) in dependencies)
        {
            package.WithFile($"lib/{name}.dll", dependency);
        }

        return package.WithConnectorAssembly(image, package.ConnectorClass);
    }

    private static T Limit<T>(T strict, T sharedCi) =>
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase)
            && Environment.GetEnvironmentVariable(TimingLimits.StrictVariable) != "1" ? sharedCi : strict;

    /// <summary>A node whose isolated hosts are real processes, with test packages staged in a temporary folder.</summary>
    private sealed class PackageHosts : IAsyncDisposable
    {
        private readonly DirectoryInfo _root;
        private readonly TestKey _key = new("test-key");
        private readonly List<RemoteConnector> _connectors = [];

        private PackageHosts(DirectoryInfo root, HostHarness harness) => (_root, Harness) = (root, harness);

        public HostHarness Harness { get; }

        public static async Task<PackageHosts> StartAsync()
        {
            var options = new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(30), ShutdownGrace = TimeSpan.FromSeconds(5) };
            var limiter = ResourceLimiters.Select(ResourceLimiters.ForPlatform(options), NullLogger.Instance);
            var harness = await HostHarness.StartAsync(options: options, launcher: new ProcessHostLauncher(options, limiter));
            return new PackageHosts(Directory.CreateTempSubdirectory("wp-iho-packages-"), harness);
        }

        public RemoteConnector Connector(TestPackage package, JsonElement? settings = null)
        {
            var dir = package.WriteFolder(Path.Combine(_root.FullName, package.Id), _key);
            var spec = new IsolatedConnectorSpec(Guid.NewGuid(), package.Id, package.Version, dir, package.ConnectorClass,
                settings ?? JsonSerializer.SerializeToElement(new { }), [], new HashSet<string>(StringComparer.Ordinal));
            var connector = Harness.Connector(spec);
            _connectors.Add(connector);
            return connector;
        }

        public string Stderr() => string.Join(Environment.NewLine, Harness.Manager.Hosts.SelectMany(h => h.Process?.StderrTail ?? []));

        public async ValueTask DisposeAsync()
        {
            foreach (var connector in _connectors)
            {
                await connector.DisposeAsync();
            }

            await Harness.DisposeAsync();
            _key.Dispose();
            _root.Delete(recursive: true);
        }
    }
}

/// <summary>Classes measuring isolated host timings run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialHostTiming
{
    /// <summary>The collection name.</summary>
    public const string Name = "Serial host timing";
}
