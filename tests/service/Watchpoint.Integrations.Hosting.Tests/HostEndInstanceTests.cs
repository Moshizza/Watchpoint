using Shouldly;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.IntegrationHost;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Results;
using Xunit;
using Outcome = Watchpoint.Integrations.HostProtocol.EndInstanceReply.Types.Outcome;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>The host's side of ending an instance that does not end by itself (IHO §9, T4.01g).</summary>
[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed class HostEndInstanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, true, Outcome.StillRunning)]
    [InlineData(true, false, Outcome.StillRunning)]
    [InlineData(true, true, Outcome.Restarting)]
    public async Task IHO_U_067_A_stuck_instance_restarts_the_host_only_when_allowed_and_started_again(bool service, bool allowed, Outcome expected)
    {
        await using var run = await EndRun.StartAsync(service);
        var (stuck, probe) = await run.InitializedAsync();
        var session = await run.SessionAsync();
        _ = stuck.StopAsync(Ct).AsTask().ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        await probe.Stopping.Task;

        var reply = await EndAsync(session, stuck.InstanceId, allowed);

        reply.Ended.Outcome.ShouldBe(expected);
        var host = run.Harness.Sessions.Single();
        if (expected == Outcome.Restarting)
        {
            (await run.Harness.Launcher.Hosts.First().Exited.WaitAsync(TimeSpan.FromSeconds(30), Ct)).ShouldBe(HostExitCodes.Restart);
            return;
        }

        // The host goes on, and no successor of the connection starts beside the stuck one without the node saying so.
        var next = Initialize(run.Context, beside: false);
        var refused = await session.RequestAsync(new Request { InstanceId = "next", Initialize = next }, TimeSpan.FromSeconds(10), null, Ct);
        refused.Initialized.PredecessorInstanceId.ShouldBe(stuck.InstanceId);
        next.BesidePredecessor = true;
        var accepted = await session.RequestAsync(new Request { InstanceId = "next", Initialize = next }, TimeSpan.FromSeconds(10), null, Ct);
        accepted.Initialized.PredecessorInstanceId.ShouldBeEmpty();
        host.InstanceCount.ShouldBe(1);
    }

    [Fact]
    public async Task IHO_U_067_An_instance_whose_calls_return_in_time_is_gone_and_so_is_an_unknown_one()
    {
        await using var run = await EndRun.StartAsync(service: true);
        var (connector, probe) = await run.InitializedAsync();
        var session = await run.SessionAsync();
        var stop = connector.StopAsync(Ct).AsTask();
        await probe.Stopping.Task;

        var ending = EndAsync(session, connector.InstanceId, allowed: true);
        probe.Release.SetResult();

        (await ending).Ended.Outcome.ShouldBe(Outcome.Gone);
        await stop;
        (await EndAsync(session, "never-there", allowed: true)).Ended.Outcome.ShouldBe(Outcome.Gone);
    }

    [Theory]
    [InlineData(true, false, false, "a1b2", true)]
    [InlineData(true, false, true, null, false)]
    [InlineData(true, false, false, "", false)]
    [InlineData(false, false, false, "a1b2", false)]
    [InlineData(true, true, false, null, true)]
    [InlineData(true, true, true, "a1b2", false)]
    public void IHO_U_068_A_restart_is_certain_only_for_an_installed_service_that_runs_as_one(bool flag, bool windows, bool interactive, string? invocation, bool certain) =>
        ServiceRestart.IsCertain(flag, windows, interactive, invocation).ShouldBe(certain);

    [Fact]
    public void IHO_U_068_Service_install_writes_the_option_that_run_reads()
    {
        ServiceInstaller.SystemdUnit(["/opt/host"], "/var/lib/host", "watchpoint-host").ShouldContain("\"run\" \"--restarted-by-service\" \"--data\"");
        ServiceInstaller.WindowsCommandLine([@"C:\host.exe"], @"C:\data").ShouldContain("run --restarted-by-service --data");
        RemoteCommand.Parse(["run", "--restarted-by-service", "--data", "x"])!.RestartedByService.ShouldBeTrue();
        RemoteCommand.Parse(["run"])!.RestartedByService.ShouldBeFalse();
        RemoteCommand.Parse(["service", "install", "--restarted-by-service"])!.Error.ShouldNotBeNull();
    }

    private static Task<Reply> EndAsync(NodeHostSession session, string instance, bool allowed) =>
        session.RequestAsync(new Request { InstanceId = instance, EndInstance = new EndInstance { AllowHostRestart = allowed } }, TimeSpan.FromSeconds(10), null, Ct);

    private static Initialize Initialize(TestConnectorContext context, bool beside) => new()
    {
        Info = context.Connection.ToProto(),
        NodeEndsInstances = true,
        BesidePredecessor = beside,
    };

    /// <summary>A connector whose stop ignores its token until the test lets it go.</summary>
    private sealed class Probe : IConnector
    {
        public TaskCompletionSource Stopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());

        public ValueTask StartAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public async ValueTask StopAsync(CancellationToken ct)
        {
            Stopping.TrySetResult();
            await Release.Task;
        }

        public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(new InventorySnapshot([], [], true));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EndRun(HostHarness harness, Probe probe) : IAsyncDisposable
    {
        private RemoteConnector? _connector;

        public HostHarness Harness { get; } = harness;

        public TestConnectorContext Context { get; } = HostHarness.Context();

        public static async Task<EndRun> StartAsync(bool service)
        {
            var probe = new Probe();
            var harness = await HostHarness.StartAsync(_ => probe);
            harness.HostOptionsOf = launch => new HostOptions
            {
                HostId = launch.HostId,
                Endpoint = launch.Endpoint,
                SessionToken = launch.Token,
                RestartedByService = service,
                EndBudget = TimeSpan.FromSeconds(1),
            };
            return new EndRun(harness, probe);
        }

        public async Task<(RemoteConnector Connector, Probe Probe)> InitializedAsync()
        {
            _connector = Harness.Connector();
            (await _connector.InitializeAsync(Context, Ct)).IsSuccess.ShouldBeTrue();
            return (_connector, probe);
        }

        public Task<NodeHostSession> SessionAsync() => Harness.Manager.Hosts.Single().GetSessionAsync(Ct);

        public async ValueTask DisposeAsync()
        {
            probe.Release.TrySetResult();
            await Harness.DisposeAsync();
        }
    }
}
