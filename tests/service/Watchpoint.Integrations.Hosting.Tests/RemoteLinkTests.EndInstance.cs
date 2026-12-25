using Shouldly;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.HostProtocol;
using Xunit;
using Outcome = Watchpoint.Integrations.HostProtocol.EndInstanceReply.Types.Outcome;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>The node ending an abandoned instance on a remote host that can do it (IHO §9, T4.01g).</summary>
public sealed partial class RemoteLinkTests
{
    [Fact]
    public async Task IHO_U_064_An_abandoned_remote_instance_the_host_ended_is_gone()
    {
        using var logs = new TestLogCollector();
        using var loggers = new TestLoggerFactory(logs);
        await using var link = await LinkAsync(loggers: loggers);
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);
        var connector = Connector(link, host);
        await using var remote = await FakeHost.ConnectAsync(Channel(link, certificate), Ending(host, "p1"));
        await connector.InitializeAsync(HostHarness.Context(), Ct);

        (await connector.AbandonAsync()).ShouldBeTrue();
        await connector.DisposeAsync();

        var end = remote.Requests.Single(r => r.KindCase == Request.KindOneofCase.EndInstance);
        end.InstanceId.ShouldBe(connector.InstanceId);
        end.EndInstance.AllowHostRestart.ShouldBeTrue();
        remote.Disposed.ShouldBeEmpty("asked to end it instead");
        logs.Entries.Count(e => e.EventId == 1974).ShouldBe(0);
    }

    [Fact]
    public async Task IHO_U_065_A_host_restart_is_waited_for_and_allowed_once_per_connection_and_hour()
    {
        using var logs = new TestLogCollector();
        using var loggers = new TestLoggerFactory(logs);
        await using var link = await LinkAsync(loggers: loggers);
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);
        var spec = Spec("/nonexistent", string.Empty);
        var first = (RemoteConnector)link.Hosts.CreateConnector(host, spec);
        var other = Connector(link, host);
        var before = await FakeHost.ConnectAsync(Channel(link, certificate), Ending(host, "p1"));
        before.End = Outcome.Restarting;
        await first.InitializeAsync(HostHarness.Context(), Ct);
        await other.InitializeAsync(HostHarness.Context(), Ct);

        var ending = first.AbandonAsync();
        await WaitUntilAsync(() => logs.Entries.Any(e => e.EventId == 1975));
        ending.IsCompleted.ShouldBeFalse("the old process has not gone yet");
        logs.Entries.Single(e => e.EventId == 1975).RenderedMessage.ShouldContain(other.Spec.ConnectionId.ToString());
        await before.DisposeAsync();
        await using var after = await FakeHost.ConnectAsync(Channel(link, certificate), Ending(host, "p2"));
        (await ending).ShouldBeTrue("another process of the host answers");

        // The same connection with the same settings, and another connection within the hour: not allowed again.
        after.End = Outcome.StillRunning;
        var again = (RemoteConnector)link.Hosts.CreateConnector(host, spec);
        await again.InitializeAsync(HostHarness.Context(), Ct);
        (await again.AbandonAsync()).ShouldBeFalse();
        await WaitUntilAsync(() => other.InstanceId.Length > 0 && after.Initializing.Contains(other.InstanceId));
        (await other.AbandonAsync()).ShouldBeFalse();
        after.Requests.Where(r => r.KindCase == Request.KindOneofCase.EndInstance).Select(r => r.EndInstance.AllowHostRestart).ShouldBe([false, false]);
        logs.Entries.Count(e => e.EventId == 1974).ShouldBe(2);
    }

    [Fact]
    public async Task IHO_U_066_An_end_a_cut_off_host_did_not_answer_is_asked_again_before_anything_starts_there()
    {
        await using var link = await LinkAsync(endWait: TimeSpan.FromMilliseconds(200));
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);
        var spec = Spec("/nonexistent", string.Empty);
        var old = (RemoteConnector)link.Hosts.CreateConnector(host, spec);
        var first = await FakeHost.ConnectAsync(Channel(link, certificate), Ending(host, "p1"));
        await old.InitializeAsync(HostHarness.Context(), Ct);
        await first.DisposeAsync();
        await WaitUntilAsync(() => link.Hosts.Find(host)?.State == HostState.Unavailable);

        (await old.AbandonAsync()).ShouldBeFalse("nothing is known of it");

        await using var back = await FakeHost.ConnectAsync(Channel(link, certificate), Ending(host, "p1"));
        await WaitUntilAsync(() => link.Hosts.Find(host)?.State == HostState.Ready);
        var successor = (RemoteConnector)link.Hosts.CreateConnector(host, spec);
        var known = new List<bool>();
        successor.PredecessorChecked += (_, e) => known.Add(e.MayRun);
        await successor.InitializeAsync(HostHarness.Context(), Ct);

        back.Requests.Select(r => r.KindCase).ShouldBe([Request.KindOneofCase.EndInstance, Request.KindOneofCase.Initialize]);
        back.Requests.First().InstanceId.ShouldBe(old.InstanceId);
        known.ShouldBe([false], "the connection said it may run; now it is known gone");
    }

    [Fact]
    public async Task IHO_U_069_A_restart_allowed_and_not_answered_counts_once_another_process_says_hello()
    {
        using var logs = new TestLogCollector();
        using var loggers = new TestLoggerFactory(logs);
        await using var link = await LinkAsync(loggers: loggers);
        var host = Guid.CreateVersion7();
        using var certificate = _trust.Pair(host);
        var spec = Spec("/nonexistent", string.Empty);
        var first = (RemoteConnector)link.Hosts.CreateConnector(host, spec);
        var before = await FakeHost.ConnectAsync(Channel(link, certificate), Ending(host, "p1"));
        before.SilentEnd = true;
        await first.InitializeAsync(HostHarness.Context(), Ct);

        var ending = first.AbandonAsync();
        await WaitUntilAsync(() => before.Requests.Any(r => r.KindCase == Request.KindOneofCase.EndInstance));
        await before.DisposeAsync();
        await WaitUntilAsync(() => link.Hosts.Find(host)?.State == HostState.Unavailable);
        await using var after = await FakeHost.ConnectAsync(Channel(link, certificate), Ending(host, "p2"));
        (await ending).ShouldBeTrue("another process answers");
        logs.Entries.Count(e => e.EventId == 1975).ShouldBe(1, "the restart is told though its answer was lost");

        after.End = Outcome.StillRunning;
        var again = (RemoteConnector)link.Hosts.CreateConnector(host, spec);
        await again.InitializeAsync(HostHarness.Context(), Ct);
        await again.AbandonAsync();
        after.Requests.Single(r => r.KindCase == Request.KindOneofCase.EndInstance).EndInstance.AllowHostRestart.ShouldBeFalse();
    }

    private static RemoteConnector Connector(Link link, Guid host) => (RemoteConnector)link.Hosts.CreateConnector(host, Spec("/nonexistent", string.Empty));

    private static Hello Ending(Guid host, string process)
    {
        var hello = Hello(host);
        hello.EndsInstances = true;
        hello.ProcessStartId = process;
        return hello;
    }
}
