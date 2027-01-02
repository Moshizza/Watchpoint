using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Xunit;
using RefreshScope = Watchpoint.Integration.Abstractions.Model.RefreshScope;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>Supervision of isolated hosts (IHO §6.2): start, readiness, liveness, restarts, crash loops, idle stop, shutdown.</summary>
public sealed class HostSupervisorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void IHO_U_018_Host_is_started_isolated_with_its_id_and_endpoint_and_the_token_only_in_its_environment()
    {
        var launcher = new ProcessHostLauncher(new HostingOptions { HostProgram = "/opt/wp/integration-host/Watchpoint.IntegrationHost" });

        var start = launcher.StartInfo("host-1", "/tmp/wp.sock", "secret-token");

        start.FileName.ShouldBe("/opt/wp/integration-host/Watchpoint.IntegrationHost");
        start.ArgumentList.ShouldBe(["--isolated", "--host-id", "host-1", "--endpoint", "/tmp/wp.sock"]);
        start.Environment[ProcessHostLauncher.TokenVariable].ShouldBe("secret-token");
        start.ArgumentList.ShouldNotContain("secret-token");
        start.UseShellExecute.ShouldBeFalse();
        start.RedirectStandardError.ShouldBeTrue();
        start.RedirectStandardInput.ShouldBeTrue("the host sees by it that the node is gone");
    }

    [Fact]
    public async Task IHO_U_018_Every_start_gets_a_new_single_use_token()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var harness = await HostHarness.StartAsync(time: time, host: (_, _) => Task.FromResult(1));
        var (host, _) = Attached(harness);

        await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct));
        await WaitUntilAsync(() => host.State == HostState.Backoff);
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => harness.Launcher.Launches.Count == 2);

        var tokens = harness.Launcher.Launches.Select(l => l.Token).ToArray();
        tokens.Distinct().Count().ShouldBe(2);
        tokens.ShouldAllBe(t => Convert.FromBase64String(t).Length == 32);
        host.TakeToken(tokens[0]).ShouldBeFalse("the token of an earlier start is not valid any more");
        host.TakeToken(tokens[1]).ShouldBeTrue();
        host.TakeToken(tokens[1]).ShouldBeFalse("a token is single use");
    }

    [Fact]
    public async Task IHO_U_018_Host_without_session_after_the_ready_timeout_is_killed()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var harness = await HostHarness.StartAsync(options: new HostingOptions(), time: time, host: Silent);
        var host = harness.Manager.Host("pkg:a@1");

        var session = host.GetSessionAsync(Ct);
        await WaitUntilAsync(() => harness.Launcher.Hosts.Count == 1);
        time.Advance(TimeSpan.FromSeconds(14));
        session.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        var error = await Should.ThrowAsync<HostLinkException>(session);
        error.Code.ShouldBe(HostingErrors.HostStartFailed);
        error.Failure.ShouldBe(Integration.Abstractions.Model.FailureCategory.Timeout);
        harness.Launcher.Hosts.Single().Killed.ShouldBeTrue();
        await WaitUntilAsync(() => host.State == HostState.Stopped);
        host.Timeline.Select(e => e.Kind).ShouldContain("readyTimeout");
    }

    [Fact]
    public async Task IHO_U_019_Host_without_status_for_the_liveness_timeout_is_killed()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var harness = await HostHarness.StartAsync(time: time, host: HelloOnly);
        var host = harness.Manager.Host("pkg:a@1");

        await host.GetSessionAsync(Ct);
        time.Advance(TimeSpan.FromSeconds(25));
        harness.Launcher.Hosts.Single().Killed.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(5));

        await WaitUntilAsync(() => harness.Launcher.Hosts.Single().Killed);
        await WaitUntilAsync(() => host.State == HostState.Stopped);
        host.Timeline.Select(e => e.Kind).ShouldContain("hung");
    }

    [Fact]
    public async Task IHO_U_019_Connector_that_times_out_three_times_in_a_row_gets_its_host_killed()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var connector = new HangingConnector();
        await using var harness = await HostHarness.StartAsync(_ => connector, new HostingOptions { LivenessTimeout = TimeSpan.FromDays(1) }, time);
        var proxy = harness.Connector();
        (await proxy.InitializeAsync(HostHarness.Context(time: time), Ct)).IsSuccess.ShouldBeTrue();
        var host = harness.Manager.Hosts.Single();

        for (var i = 1; i <= 3; i++)
        {
            var refresh = proxy.RefreshAsync(RefreshScope.All, Ct).AsTask();
            await connector.Refreshing.WaitAsync(Ct);
            time.Advance(TimeSpan.FromSeconds(60));
            (await Should.ThrowAsync<HostLinkException>(refresh)).Code.ShouldBe(HostingErrors.LinkTimeout);
            harness.Launcher.Hosts.First().Killed.ShouldBe(i == 3);
        }

        host.Timeline.Select(e => e.Kind).ShouldContain("hung");
        await proxy.DisposeAsync();
    }

    [Fact]
    public async Task IHO_U_020_Restart_delays_follow_the_sequence_and_repeat_the_last()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var harness = await HostHarness.StartAsync(options: new HostingOptions { CrashLoopCount = 100 }, time: time, host: (_, _) => Task.FromResult(1));
        var (host, _) = Attached(harness);
        await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct));

        foreach (var seconds in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            await WaitUntilAsync(() => host.State == HostState.Backoff);
            var launches = harness.Launcher.Launches.Count;
            time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            harness.Launcher.Launches.Count.ShouldBe(launches, $"no restart before {seconds} s");
            time.Advance(TimeSpan.FromMilliseconds(1));
            await WaitUntilAsync(() => harness.Launcher.Launches.Count == launches + 1);
        }

        host.Restarts.ShouldBe(8);
    }

    [Fact]
    public async Task IHO_U_020_Host_without_instances_is_not_restarted()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var harness = await HostHarness.StartAsync(time: time, host: (_, _) => Task.FromResult(1));
        var host = harness.Manager.Host("pkg:a@1");

        await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct));
        await WaitUntilAsync(() => host.State == HostState.Stopped);
        time.Advance(TimeSpan.FromMinutes(5));

        harness.Launcher.Launches.Count.ShouldBe(1);
    }

    [Fact]
    public async Task IHO_U_021_Crash_loop_faults_the_host_and_its_connections_then_retries_once_after_the_cooldown()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var observer = new RecordingObserver();
        await using var harness = await HostHarness.StartAsync(time: time, host: (_, _) => Task.FromResult(1), observers: [observer]);
        var (host, proxy) = Attached(harness);
        var faults = new ConcurrentQueue<string>();
        proxy.HostFaulted += (_, e) => faults.Enqueue(e.Code);
        await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct));

        foreach (var seconds in new[] { 1, 2, 4, 8 })
        {
            await WaitUntilAsync(() => host.State == HostState.Backoff);
            time.Advance(TimeSpan.FromSeconds(seconds));
        }

        await WaitUntilAsync(() => host.State == HostState.Faulted);
        harness.Launcher.Launches.Count.ShouldBe(5);
        faults.ShouldBe(["irt.host.crash_loop"]);
        observer.Events.ShouldContain(e => e.Event.Kind == "crashLoop" && e.State == HostState.Faulted);
        (await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct))).Code.ShouldBe(HostingErrors.HostCrashLoop);

        time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        harness.Launcher.Launches.Count.ShouldBe(5);
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => harness.Launcher.Launches.Count == 6);

        // The retry failed: faulted again at once, no back-off.
        await WaitUntilAsync(() => host.State == HostState.Faulted && faults.Count == 2);
        time.Advance(TimeSpan.FromMinutes(5));
        harness.Launcher.Launches.Count.ShouldBe(6);
    }

    [Fact]
    public async Task IHO_U_021_Manual_restart_leaves_the_crash_loop_at_once()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var crash = true;
        await using var harness = await HostHarness.StartAsync(time: time, host: (launch, ct) => crash ? Task.FromResult(1) : HelloOnly(launch, ct));
        var (host, _) = Attached(harness);
        await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct));
        foreach (var seconds in new[] { 1, 2, 4, 8 })
        {
            await WaitUntilAsync(() => host.State == HostState.Backoff);
            time.Advance(TimeSpan.FromSeconds(seconds));
        }

        await WaitUntilAsync(() => host.State == HostState.Faulted);
        crash = false;
        host.Restart();

        await WaitUntilAsync(() => host.State == HostState.Ready);
        harness.Launcher.Launches.Count.ShouldBe(6);
    }

    [Fact]
    public async Task IHO_U_028_Directory_shows_hosts_with_stable_ids_and_disables_and_enables_them()
    {
        var probe = new ProbeConnector();
        var observer = new RecordingObserver();
        await using var harness = await HostHarness.StartAsync(_ => probe, observers: [observer]);
        IIsolatedHostDirectory directory = harness.Manager;
        var spec = HostHarness.Spec();
        var key = IsolationGroups.KeyOf(spec);
        await using var proxy = harness.Connector(spec);
        var faults = new ConcurrentQueue<string>();
        ((IHostedInstance)proxy).HostFaulted += (_, e) => faults.Enqueue(e.Code);
        using var node = HostHarness.Context();
        (await proxy.InitializeAsync(node, Ct)).IsSuccess.ShouldBeTrue();
        var host = harness.Manager.Host(key);

        // Ids are stable for a group key on a machine.
        host.HostId.ShouldBe(HostIds.Isolated(Environment.MachineName, key));
        HostIds.Isolated(Environment.MachineName, key).ShouldNotBe(HostIds.Isolated(Environment.MachineName, "pkg:other@1.0.0"));
        HostIds.Isolated("other-machine", key).ShouldNotBe(host.HostId);
        var ready = directory.Find(host.HostId).ShouldNotBeNull();
        ready.State.ShouldBe(HostState.Ready);
        ready.Enabled.ShouldBeTrue();
        ready.GroupKey.ShouldBe(key);
        ready.Connections.ShouldBe([spec.ConnectionId]);
        ready.ProcessId.ShouldNotBeNull();
        ready.Version.ShouldNotBeNullOrEmpty();
        directory.Hosts.Select(h => h.Id).ShouldBe([host.HostId]);
        directory.Find(Guid.NewGuid()).ShouldBeNull();

        // Disabled: stopped, its connections faulted, not restarted, not started again.
        directory.SetEnabled(host.HostId, false);
        faults.ShouldBe([HostingErrors.ConnectionHostDisabled]);
        await WaitUntilAsync(() => host.State == HostState.Stopped);
        directory.Find(host.HostId)!.Enabled.ShouldBeFalse();
        directory.Restart(host.HostId).ShouldBeFalse();
        (await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct))).Code.ShouldBe(HostingErrors.HostDisabled);
        var launches = harness.Launcher.Launches.Count;

        // Enabled again: it starts for its instance, which initializes again in it.
        directory.SetEnabled(host.HostId, true);
        await WaitUntilAsync(() => host.State == HostState.Ready && harness.Launcher.Launches.Count == launches + 1);
        observer.Events.Select(e => e.Event.Kind).ShouldContain("disabled");
        observer.Events.Select(e => e.Event.Kind).ShouldContain("enabled");
        directory.Restart(host.HostId).ShouldBeTrue();
        await WaitUntilAsync(() => host.State == HostState.Ready && harness.Launcher.Launches.Count == launches + 2);

        // A host disabled before this node created it starts disabled, without a timeline entry.
        var otherKey = "pkg:other@1.0.0";
        directory.SetEnabled(HostIds.Isolated(Environment.MachineName, otherKey), false);
        var other = harness.Manager.Host(otherKey);
        other.Enabled.ShouldBeFalse();
        other.Timeline.ShouldBeEmpty();
    }

    [Fact]
    public async Task IHO_U_022_Crash_records_the_exit_code_and_the_stderr_tail_in_the_timeline()
    {
        await using var harness = await HostHarness.StartAsync(host: (launch, _) =>
        {
            launch.Stderr.Enqueue("Unhandled exception. System.InvalidOperationException: boom");
            launch.Stderr.Enqueue("   at Vendor.Test.Connector.Poll()");
            return Task.FromResult(42);
        });
        var host = harness.Manager.Host("pkg:a@1");

        await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct));
        await WaitUntilAsync(() => host.State == HostState.Stopped);

        var exited = host.Timeline.Single(e => e.Kind == "exited");
        exited.ExitCode.ShouldBe(42);
        exited.StderrTail.ShouldBe(["Unhandled exception. System.InvalidOperationException: boom", "   at Vendor.Test.Connector.Poll()"]);
        host.Timeline.Select(e => e.Kind).ShouldBe(["starting", "exited"]);
    }

    [Fact]
    public async Task IHO_U_023_Shutdown_lets_the_host_stop_its_connections_and_exit()
    {
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        var proxy = harness.Connector();
        (await proxy.InitializeAsync(HostHarness.Context(), Ct)).IsSuccess.ShouldBeTrue();
        await proxy.StartAsync(Ct);
        var host = harness.Manager.Hosts.Single();

        await harness.Manager.ShutdownAsync(Ct);

        (await harness.Launcher.Hosts.Single().Exited).ShouldBe(0);
        harness.Launcher.Hosts.Single().Killed.ShouldBeFalse();
        probe.StopCount.ShouldBe(1);
        probe.Disposed.ShouldBeTrue();
        host.State.ShouldBe(HostState.Stopped);
        (await Should.ThrowAsync<HostLinkException>(host.GetSessionAsync(Ct))).Code.ShouldBe(HostingErrors.HostUnavailable);
    }

    [Fact]
    public async Task IHO_U_023_Host_that_does_not_exit_is_killed_30_s_after_the_shutdown()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var harness = await HostHarness.StartAsync(options: new HostingOptions(), time: time, host: HelloOnly);
        var host = harness.Manager.Host("pkg:a@1");
        await host.GetSessionAsync(Ct);

        var shutdown = harness.Manager.ShutdownAsync(Ct);
        await WaitUntilAsync(() => host.State == HostState.Stopping);
        time.Advance(TimeSpan.FromSeconds(29));
        harness.Launcher.Hosts.Single().Killed.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        await shutdown;
        harness.Launcher.Hosts.Single().Killed.ShouldBeTrue();
        await WaitUntilAsync(() => host.State == HostState.Stopped);
        time.Advance(TimeSpan.FromMinutes(5));
        harness.Launcher.Launches.Count.ShouldBe(1);
    }

    [Fact]
    public async Task IHO_U_017_Host_stops_after_its_last_instance_and_starts_again_on_next_use()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var harness = await HostHarness.StartAsync(_ => new ProbeConnector(), new HostingOptions { LivenessTimeout = TimeSpan.FromDays(1) }, time);
        var first = harness.Connector();
        (await first.InitializeAsync(HostHarness.Context(time: time), Ct)).IsSuccess.ShouldBeTrue();
        var host = harness.Manager.Hosts.Single();

        await first.DisposeAsync();
        time.Advance(TimeSpan.FromSeconds(59));
        host.State.ShouldBe(HostState.Ready);

        // A new instance within the delay keeps the host.
        var second = harness.Connector();
        (await second.InitializeAsync(HostHarness.Context(time: time), Ct)).IsSuccess.ShouldBeTrue();
        time.Advance(TimeSpan.FromSeconds(5));
        host.State.ShouldBe(HostState.Ready);
        await second.DisposeAsync();
        time.Advance(TimeSpan.FromSeconds(60));

        await WaitUntilAsync(() => host.State == HostState.Stopped);
        (await harness.Launcher.Hosts.Single().Exited).ShouldBe(0);
        host.Timeline.Select(e => e.Kind).ShouldContain("idleStop");

        var third = harness.Connector();
        (await third.InitializeAsync(HostHarness.Context(time: time), Ct)).IsSuccess.ShouldBeTrue();
        harness.Launcher.Launches.Count.ShouldBe(2);
        await third.DisposeAsync();
    }

    /// <summary>A host that never opens its session.</summary>
    private static async Task<int> Silent(HostLaunch launch, CancellationToken ct)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
        return 0;
    }

    /// <summary>A host that opens its session, then neither sends its status nor answers anything (also not Shutdown).</summary>
    private static async Task<int> HelloOnly(HostLaunch launch, CancellationToken ct)
    {
        using var link = new RawHostLink(HostLinkChannel.Create(launch.Endpoint));
        await link.SendHelloAsync(launch);
        await link.ReadAsync(ct);
        await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
        return 0;
    }

    [Fact]
    public async Task IHO_U_059_Connections_that_start_at_once_get_one_host_known_by_its_key_and_its_id()
    {
        await using var harness = await HostHarness.StartAsync();
        using var together = new Barrier(2);

        // Many first uses: a race between two of them shows in a few of the keys.
        const int Keys = 5000;
        var hosts = new IsolatedHost[2][];
        var callers = Enumerable.Range(0, 2).Select(caller => new Thread(() =>
        {
            hosts[caller] = new IsolatedHost[Keys];
            for (var i = 0; i < Keys; i++)
            {
                together.SignalAndWait(Ct);
                hosts[caller][i] = harness.Manager.Host("group-" + i);
            }
        })).ToList();
        callers.ForEach(c => c.Start());
        callers.ForEach(c => c.Join());

        for (var i = 0; i < Keys; i++)
        {
            var host = hosts[0][i];
            hosts[1][i].ShouldBeSameAs(host);

            // The host found by id is the one a session is accepted for: it must be the one that was handed out and is launched.
            host.StartDisabled();
            harness.Manager.Find(host.HostId)!.Enabled.ShouldBeFalse("the host known by id is another one than that of group-" + i);
        }
    }

    [Fact]
    public async Task IHO_U_060_The_shutdown_ends_only_once_the_host_is_stopped()
    {
        var process = new LateExitProcess();
        await using var harness = await HostHarness.StartAsync(launcher: new OneProcessLauncher(process));
        var (host, _) = Attached(harness);
        var session = host.GetSessionAsync(Ct);

        var stopping = host.ShutdownAsync(TimeSpan.FromSeconds(10), Ct);

        // The shutdown saw the exit; the watcher of the process, which records it, not yet.
        stopping.IsCompleted.ShouldBeFalse("the host is still " + host.State);
        process.SeenByTheWatcher.SetResult(0);
        await stopping;
        host.State.ShouldBe(HostState.Stopped);
        host.Timeline.Select(e => e.Kind).ShouldContain("stopped");
        await Should.ThrowAsync<HostLinkException>(session);
    }

    /// <summary>A host with one attached instance (restarts are for instances).</summary>
    private static (IsolatedHost Host, RemoteConnector Proxy) Attached(HostHarness harness)
    {
        var spec = HostHarness.Spec();
        var proxy = harness.Connector(spec);
        var host = harness.Manager.Host(IsolationGroups.KeyOf(spec));
        host.Attach(proxy);
        return (host, proxy);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(until, "condition not met in time");
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, Ct);
        }
    }

    private sealed class RecordingObserver : IHostObserver
    {
        public ConcurrentQueue<(string HostId, HostState State, HostTimelineEvent Event)> Events { get; } = new();

        public void OnHostEvent(string hostId, string groupKey, HostState state, HostTimelineEvent timelineEvent) => Events.Enqueue((hostId, state, timelineEvent));
    }

    /// <summary>A process whose exit reaches the watcher (the first to wait for it) only when the test says so, all others at once.</summary>
    private sealed class LateExitProcess : IHostProcess
    {
        private int _waiters;

        public TaskCompletionSource<int> SeenByTheWatcher { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> Exited => Interlocked.Increment(ref _waiters) == 1 ? SeenByTheWatcher.Task : Task.FromResult(0);

        public IReadOnlyList<string> StderrTail => [];

        public void Kill()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class OneProcessLauncher(IHostProcess process) : IHostLauncher
    {
        public IHostProcess Launch(string hostId, string endpoint, string token, HostStart start) => process;
    }

    /// <summary>A connector whose refresh never returns (a hung connector thread).</summary>
    private sealed class HangingConnector : ProbeConnector, IStateRefresh
    {
        public SemaphoreSlim Refreshing { get; } = new(0);

        public async ValueTask RefreshAsync(RefreshScope scope, CancellationToken ct)
        {
            Refreshing.Release();
            await new TaskCompletionSource().Task;
        }
    }
}
