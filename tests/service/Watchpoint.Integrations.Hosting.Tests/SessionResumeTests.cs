using System.Collections.Concurrent;
using Shouldly;
using Watchpoint.IntegrationHost;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Values;
using Xunit;
using DeviceKey = Watchpoint.Integration.Abstractions.Model.DeviceKey;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>Sessions that survive a dropped link (IHO §5.4).</summary>
public sealed class SessionResumeTests
{
    private static readonly DeviceKey _door = new("srv", "door-1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IHO_U_015_Resume_within_the_window_keeps_the_connections_and_delivers_what_was_reported_meanwhile()
    {
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        harness.HostOptionsOf = Reconnecting(TimeSpan.FromMilliseconds(200));
        var proxy = harness.Connector();
        using var node = HostHarness.Context();
        (await proxy.InitializeAsync(node, Ct)).IsSuccess.ShouldBeTrue();
        await proxy.StartAsync(Ct);
        var host = harness.Manager.Hosts.Single();
        var session = host.Session!;

        session.DropLink();
        probe.Context!.Sink.ReportProperty(_door, "p.value", WpValue.Int(7));

        await WaitUntilAsync(() => host.Timeline.Any(e => e.Kind == "resumed"));
        await WaitUntilAsync(() => node.Sink.Properties.Count == 1);
        node.Sink.Properties.Single().Value.ShouldBe(WpValue.Int(7));
        host.Session.ShouldBeSameAs(session);
        session.IsAttached.ShouldBeTrue();
        harness.Launcher.Launches.Count.ShouldBe(1);
        probe.StartCount.ShouldBe(1, "the connector kept running in the host");
        node.Health.History.ShouldNotContain(h => h.Reason != null && h.Reason.Key == "hostRestarted");
        (await proxy.DescribeAsync(Ct)).Servers.ShouldNotBeEmpty();
        await proxy.DisposeAsync();
    }

    [Fact]
    public async Task IHO_U_015_After_the_window_the_host_is_restarted_and_its_connections_with_it()
    {
        var probes = new ConcurrentQueue<ProbeConnector>();
        await using var harness = await HostHarness.StartAsync(_ =>
        {
            var probe = new ProbeConnector();
            probes.Enqueue(probe);
            return probe;
        }, new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(10), ShutdownGrace = TimeSpan.FromSeconds(2), ResumeWindow = TimeSpan.FromMilliseconds(300) });
        harness.HostOptionsOf = Reconnecting(TimeSpan.FromHours(1));
        var proxy = harness.Connector();
        using var node = HostHarness.Context();
        (await proxy.InitializeAsync(node, Ct)).IsSuccess.ShouldBeTrue();
        await proxy.StartAsync(Ct);
        var host = harness.Manager.Hosts.Single();

        host.Session!.DropLink();

        await WaitUntilAsync(() => probes.Count == 2 && probes.Last().StartCount == 1);
        harness.Launcher.Launches.Count.ShouldBe(2);
        harness.Launcher.Hosts.First().Killed.ShouldBeTrue();
        host.Timeline.Select(e => e.Kind).ShouldContain("linkLost");
        host.Timeline.ShouldContain(e => e.Kind == "exited" && e.Detail.StartsWith("linkLost", StringComparison.Ordinal));
        node.Health.History.ShouldContain(h => h.Reason != null && h.Reason.Key == "hostRestarted");
        await proxy.DisposeAsync();
    }

    [Fact]
    public async Task IHO_U_015_Resume_needs_the_session_token_and_starts_a_new_session_when_the_node_cannot_replay()
    {
        var first = new TaskCompletionSource<(HostLaunch Launch, Welcome Welcome)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await HostHarness.StartAsync(host: async (launch, ct) =>
        {
            using var link = new RawHostLink(HostLinkChannel.Create(launch.Endpoint));
            await link.SendHelloAsync(launch);
            first.TrySetResult((launch, (await link.ReadAsync(ct))!.Welcome));
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
            return 0;
        });
        var host = harness.Manager.Host("pkg:a@1");
        await host.GetSessionAsync(Ct);
        var (launch, welcome) = await first.Task.WaitAsync(Ct);
        welcome.ResumeToken.ShouldNotBeEmpty();
        welcome.Resumed.ShouldBeFalse();

        // A wrong token is refused.
        host.Session!.DropLink();
        await WaitUntilAsync(() => !host.Session!.IsAttached);
        using (var wrong = harness.Open())
        {
            await wrong.SendAsync(Resume(launch.HostId, Convert.ToBase64String(new byte[32]), 0));
            var refused = await wrong.ReadAsync(Ct);
            refused!.Welcome.Accepted.ShouldBeFalse();
            refused.Welcome.Refusal.Code.ShouldBe(HostingErrors.SessionRefused);
        }

        // Within the window, with what the node still keeps: the same session goes on.
        using (var resumed = harness.Open())
        {
            await resumed.SendAsync(Resume(launch.HostId, welcome.ResumeToken, 0));
            var answer = (await resumed.ReadAsync(Ct))!.Welcome;
            answer.Accepted.ShouldBeTrue();
            answer.Resumed.ShouldBeTrue();
            answer.SessionId.ShouldBe(welcome.SessionId);
            await WaitUntilAsync(() => host.Session!.IsAttached);
            host.Session!.DropLink();
        }

        // Asking for messages the node does not have: accepted with a new session, the connections start from scratch.
        await WaitUntilAsync(() => !host.Session!.IsAttached);
        using var fresh = harness.Open();
        await fresh.SendAsync(Resume(launch.HostId, welcome.ResumeToken, 1_000_000));
        var restarted = (await fresh.ReadAsync(Ct))!.Welcome;
        restarted.Accepted.ShouldBeTrue(string.Join(" / ", host.Timeline.Select(e => e.Kind + ":" + e.Detail)));
        restarted.Resumed.ShouldBeFalse();
        restarted.SessionId.ShouldNotBe(welcome.SessionId);
        restarted.ResumeToken.ShouldNotBe(welcome.ResumeToken);
        harness.Launcher.Launches.Count.ShouldBe(1);
    }

    private static Func<HostLaunch, HostOptions> Reconnecting(TimeSpan delay) =>
        launch => new HostOptions { HostId = launch.HostId, Endpoint = launch.Endpoint, SessionToken = launch.Token, ReconnectDelay = delay };

    private static HostToNode Resume(string hostId, string token, ulong lastNodeSeq) =>
        new() { Hello = new Hello { HostId = hostId, MinProtocol = 1, MaxProtocol = 1, Kind = HostKind.Isolated, HostVersion = "test", ResumeToken = token, LastNodeSeq = lastNodeSeq } };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(until, "condition not met in time");
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, Ct);
        }
    }
}
