using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.IntegrationHost;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.Loading.Packages;
using Watchpoint.Integrations.Testing;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>Ending an instance in the real remote host program (IHO §9, T4.01g): its own process, its durable buffer.</summary>
[Trait("layer", "I")]
[Trait("spec", "IHO")]
public sealed class RemoteEndInstanceProcessTests : IDisposable
{
    private readonly RemoteLinkTests _node = new();

    public void Dispose() => _node.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Ignores its token; the setting "stopSeconds" says how long it takes (0 = it never returns).
    private const string SlowStop = """
        private int _seconds;
        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());
        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
        {
            _seconds = context.Settings.GetProperty("stopSeconds").GetInt32();
            return ValueTask.FromResult(Result.Success());
        }
        public async ValueTask StopAsync(CancellationToken ct) =>
            await Task.Delay(_seconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(_seconds));
        """;

    // Reports an event as it stops: what it observes while the host restarts must reach the node.
    private const string Reporting = """
        private IConnectorContext _context = null!;
        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());
        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
        {
            _context = context;
            return ValueTask.FromResult(Result.Success());
        }
        public ValueTask StopAsync(CancellationToken ct)
        {
            _context.Sink.ReportEvent(new DeviceKey("root", "door-1"), "doorPosition.forced");
            return ValueTask.CompletedTask;
        }
        """;

    [Fact]
    public async Task IHO_I_017_A_real_host_says_gone_when_the_instance_ends_in_time()
    {
        await using var run = await ProcessRun.StartAsync(_node, service: false);
        var (slow, _) = await run.InitializeAsync("vendor.slow", SlowStop, """{"stopSeconds":2}""");
        var stop = slow.StopAsync(Ct).AsTask();

        (await slow.AbandonAsync()).ShouldBeTrue(run.Output);

        run.Process.HasExited.ShouldBeFalse();
        await stop;
    }

    [Fact]
    public async Task IHO_I_018_A_real_host_that_is_no_service_goes_on_and_says_the_instance_still_runs()
    {
        await using var run = await ProcessRun.StartAsync(_node, service: false);
        var (stuck, _) = await run.InitializeAsync("vendor.stuck", SlowStop, """{"stopSeconds":0}""");
        var (other, _) = await run.InitializeAsync("vendor.other", Reporting, "{}");
        _ = stuck.StopAsync(Ct).AsTask().ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);

        (await stuck.AbandonAsync()).ShouldBeFalse(run.Output);

        run.Process.HasExited.ShouldBeFalse(run.Output);
        (await other.TestAsync(Ct)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task IHO_I_019_A_real_service_host_restarts_and_the_other_connection_keeps_its_observations()
    {
        await using var run = await ProcessRun.StartAsync(_node, service: true);
        var (stuck, _) = await run.InitializeAsync("vendor.stuck", SlowStop, """{"stopSeconds":0}""");
        var (other, context) = await run.InitializeAsync("vendor.other", Reporting, "{}");
        var process = run.Process;
        _ = stuck.StopAsync(Ct).AsTask().ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);

        var ending = stuck.AbandonAsync();
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

        process.ExitCode.ShouldBe(HostExitCodes.Restart, run.Output);
        ending.IsCompleted.ShouldBeFalse("gone only once another process answers");
        run.Start(); // as the service manager does
        (await ending.WaitAsync(TimeSpan.FromSeconds(60), Ct)).ShouldBeTrue(run.Output);
        await Eventually.UntilAsync(() => context.Sink.Events.Count == 1, TimeSpan.FromSeconds(30), "what it reported while it stopped", ct: Ct);
        await Eventually.UntilAsync(async () => await TriesAsync(other), TimeSpan.FromSeconds(30), "the other connection runs in the new process", ct: Ct);
    }

    [Fact]
    public async Task IHO_I_020_A_real_host_with_nothing_else_to_stop_still_answers_before_it_restarts()
    {
        using var logs = new TestLogCollector();
        using var loggers = new TestLoggerFactory(logs);
        await using var run = await ProcessRun.StartAsync(_node, service: true, loggers);
        var (stuck, _) = await run.InitializeAsync("vendor.stuck", SlowStop, """{"stopSeconds":0}""");
        var process = run.Process;
        _ = stuck.StopAsync(Ct).AsTask().ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);

        var ending = stuck.AbandonAsync();
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

        // The answer reached the node from the process that ended: no other one has run yet.
        await Eventually.UntilAsync(() => logs.Entries.Any(e => e.EventId == 1975), TimeSpan.FromSeconds(10), "the answer arrived: " + run.Output, ct: Ct);
        run.Start();
        (await ending.WaitAsync(TimeSpan.FromSeconds(60), Ct)).ShouldBeTrue(run.Output);
    }

    private static async Task<bool> TriesAsync(RemoteConnector connector)
    {
        try
        {
            return (await connector.TestAsync(Ct)).Success;
        }
        catch (HostLinkException)
        {
            return false;
        }
    }

    /// <summary>A node's host link and the host program, paired by writing its data folder.</summary>
    private sealed class ProcessRun : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wp-iho-end-");
        private readonly TestKey _key = new("test-key");
        private readonly ConcurrentQueue<string> _output = new();
        private readonly List<Process> _processes = [];
        private readonly List<RemoteConnector> _connectors = [];
        private RemoteLinkTests.Link _link = null!;
        private Guid _host;
        private bool _service;

        public Process Process => _processes[^1];

        public string Output => string.Join(Environment.NewLine, _output);

        public static async Task<ProcessRun> StartAsync(RemoteLinkTests tests, bool service, ILoggerFactory? loggers = null)
        {
            var run = new ProcessRun { _service = service, _host = Guid.CreateVersion7() };
            tests._trust.SitePackageKeys = [new PackageKey(run._key.KeyId, run._key.PublicKey, Development: false)];
            run._link = await tests.LinkAsync(loggers: loggers);

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var certificate = tests._pki.ClientFor(key, run._host.ToString("D"));
            tests._trust.Hosts[run._host] = new RemoteHostCredential(run._host, true, FakeRemoteHostTrust.Thumbprint(certificate), null);
            new RemoteHostStore(run.Data).Save(new RemoteHostConfig(run._host.ToString("D"), [run._link.Address], tests._pki.Ca.ExportCertificatePem(), certificate.ExportCertificatePem()), key);
            run.Start();
            return run;
        }

        private string Data => Path.Combine(_root.FullName, "host");

        public void Start()
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "integration-host");
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
            start.ArgumentList.Add(Path.Combine(folder, "Watchpoint.IntegrationHost.dll"));
            start.ArgumentList.Add("run");
            start.Environment.Remove("INVOCATION_ID");
            if (_service)
            {
                start.ArgumentList.Add(ServiceRestart.Flag);
                start.Environment["INVOCATION_ID"] = "test";
            }

            start.ArgumentList.Add("--data");
            start.ArgumentList.Add(Data);
            var process = System.Diagnostics.Process.Start(start)!;
            process.OutputDataReceived += (_, e) => _output.Enqueue(e.Data ?? string.Empty);
            process.ErrorDataReceived += (_, e) => _output.Enqueue(e.Data ?? string.Empty);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _processes.Add(process);
        }

        public async Task<(RemoteConnector Connector, Integration.Testing.Fakes.TestConnectorContext Context)> InitializeAsync(string name, string members, string settings)
        {
            await Eventually.UntilAsync(() => _link.Hosts.Find(_host)?.State == HostState.Ready, TimeSpan.FromSeconds(30), "the host connects: " + Output, ct: Ct);
            // The test context's connection names its package; the two differ by content (their hash).
            var package = IsolatedPackageTests.Package(HostHarness.Context().Connection.PackageId, members, []);
            var dir = package.WriteFolder(Path.Combine(_root.FullName, name), _key);
            var json = JsonDocument.Parse(settings).RootElement.Clone();
            var spec = new IsolatedConnectorSpec(Guid.NewGuid(), package.Id, package.Version, dir, package.ConnectorClass, json, [], new HashSet<string>(StringComparer.Ordinal))
            {
                PackageSha256 = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(dir, "manifest.json"), Ct))),
            };
            var connector = (RemoteConnector)_link.Hosts.CreateConnector(_host, spec);
            _connectors.Add(connector);
            var context = HostHarness.Context(json);
            (await connector.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue(Output);
            return (connector, context);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var process in _processes)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }

                process.Dispose();
            }

            foreach (var connector in _connectors)
            {
                await connector.DisposeAsync();
            }

            await _link.DisposeAsync();
            _key.Dispose();
            _root.Delete(recursive: true);
        }
    }
}
