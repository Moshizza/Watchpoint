using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.Testing;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>
/// The service is gone without a word (killed, crashed): its isolated hosts end by themselves (IHO §6.2). A process of its own
/// plays the service, so that it can be killed: this test program, started again for <see cref="IHO_I_023_Service_of_the_other_tests"/>.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "IHO")]
public sealed class ServiceDeathTests : IDisposable
{
    private const string FolderVariable = "WATCHPOINT_TEST_SERVICE_FOLDER";
    private const string LimiterVariable = "WATCHPOINT_TEST_SERVICE_LIMITER";

    // Says in a file that it is asked to stop.
    private const string Obedient = """
        private string _stopped = "";
        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());
        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
        {
            _stopped = context.Settings.GetProperty("stopped").GetString()!;
            return ValueTask.FromResult(Result.Success());
        }
        public async ValueTask StopAsync(CancellationToken ct) => await System.IO.File.WriteAllTextAsync(_stopped, "", ct);
        """;

    // Neither its stop nor a thread of its own ever ends.
    private const string Stuck = """
        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());
        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
        {
            new System.Threading.Thread(() => new System.Threading.ManualResetEvent(false).WaitOne()).Start();
            return ValueTask.FromResult(Result.Success());
        }
        public ValueTask StopAsync(CancellationToken ct)
        {
            new System.Threading.ManualResetEvent(false).WaitOne();
            return ValueTask.CompletedTask;
        }
        """;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wp-iho-dead-");
    private Process? _host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string StoppedFile => Path.Combine(_root.FullName, "stopped");

    private string PidFile => Path.Combine(_root.FullName, "pid");

    public void Dispose()
    {
        if (_host is { HasExited: false })
        {
            _host.Kill();
            _host.WaitForExit();
        }

        _host?.Dispose();
        _root.Delete(recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IHO_I_023_A_host_whose_service_is_killed_stops_its_connections_and_ends(bool limiterOfTheMachine)
    {
        var host = await HostOfAKilledServiceAsync(Obedient, limiterOfTheMachine);

        await Eventually.UntilAsync(() => Ended(host), TimeSpan.FromSeconds(5), "the host ends at once, not when its session can no longer be resumed", ct: Ct);

        // A Job Object of Windows ends it with the service, without a stop.
        if (!OperatingSystem.IsWindows() || !limiterOfTheMachine)
        {
            File.Exists(StoppedFile).ShouldBeTrue("its connector was stopped");
        }
    }

    [Fact]
    public async Task IHO_I_024_A_host_whose_service_is_killed_ends_also_when_a_connector_does_not()
    {
        var host = await HostOfAKilledServiceAsync(Stuck, limiterOfTheMachine: false);

        await Eventually.UntilAsync(() => Ended(host), TimeSpan.FromSeconds(20), "the host ends with the connector that does not stop", ct: Ct);
    }

    /// <summary>Not a test of its own: the service of the other two. It runs one isolated connection until it is killed.</summary>
    [Fact(Explicit = true)]
    public async Task IHO_I_023_Service_of_the_other_tests()
    {
        var root = Environment.GetEnvironmentVariable(FolderVariable);
        Assert.SkipWhen(root is null, "Started by the other tests of this class only.");
        var options = new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(30) };
        using var key = new TestKey("test-key");
        IResourceLimiter limiter = Environment.GetEnvironmentVariable(LimiterVariable) == "machine"
            ? ResourceLimiters.Select(ResourceLimiters.ForPlatform(options), NullLogger.Instance)
            : new HeapLimitLimiter();
        await using var harness = await HostHarness.StartAsync(options: options, launcher: new ProcessHostLauncher(options, limiter));
        var package = IsolatedPackageTests.Package(HostHarness.Context().Connection.PackageId, await File.ReadAllTextAsync(Path.Combine(root, "members"), Ct), []);
        var settings = JsonSerializer.SerializeToElement(new { stopped = Path.Combine(root, "stopped") });
        await using var connector = harness.Connector(new IsolatedConnectorSpec(Guid.NewGuid(), package.Id, package.Version, package.WriteFolder(Path.Combine(root, "package"), key),
            package.ConnectorClass, settings, [], new HashSet<string>(StringComparer.Ordinal)));
        using var context = HostHarness.Context(settings);
        (await connector.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue();

        var written = Path.Combine(root, "pid.new");
        await File.WriteAllTextAsync(written, harness.Manager.Hosts.Single().ProcessId!.Value.ToString(CultureInfo.InvariantCulture), Ct);
        File.Move(written, Path.Combine(root, "pid"));
        await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, Ct);
    }

    private async Task<Process> HostOfAKilledServiceAsync(string members, bool limiterOfTheMachine)
    {
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "members"), members, Ct);
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _root.FullName,
        };
        foreach (var argument in new[] { Path.Combine(AppContext.BaseDirectory, "Watchpoint.Integrations.Hosting.Tests.dll"), "-explicit", "only", "-method", "*" + nameof(IHO_I_023_Service_of_the_other_tests) })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment[FolderVariable] = _root.FullName;
        start.Environment[LimiterVariable] = limiterOfTheMachine ? "machine" : "";
        var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var service = Process.Start(start)!;
        service.OutputDataReceived += (_, e) => output.Enqueue(e.Data ?? string.Empty);
        service.ErrorDataReceived += (_, e) => output.Enqueue(e.Data ?? string.Empty);
        service.BeginOutputReadLine();
        service.BeginErrorReadLine();
        try
        {
            await Eventually.UntilAsync(
                () => File.Exists(PidFile) || (service.HasExited ? throw new InvalidOperationException(string.Join(Environment.NewLine, output)) : false),
                TimeSpan.FromSeconds(60), "the service runs its connection", ct: Ct);
            _host = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(PidFile, Ct), CultureInfo.InvariantCulture));
            _host.HasExited.ShouldBeFalse();
            return _host;
        }
        finally
        {
            if (!service.HasExited)
            {
                service.Kill(entireProcessTree: false);
            }

            await service.WaitForExitAsync(CancellationToken.None);
        }
    }

    /// <summary>Whether a process that is no child of this one has ended; one that nobody has buried yet (a zombie) has.</summary>
    private static bool Ended(Process process)
    {
        if (process.HasExited || !OperatingSystem.IsLinux())
        {
            return process.HasExited;
        }

        try
        {
            var stat = File.ReadAllText($"/proc/{process.Id}/stat");
            return stat[(stat.LastIndexOf(')') + 2)..][0] is 'Z' or 'X';
        }
        catch (IOException)
        {
            return true;
        }
    }
}
