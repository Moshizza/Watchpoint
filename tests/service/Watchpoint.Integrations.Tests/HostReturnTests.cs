using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>Connections that wait for their remote host start when it is back (IHO §9, IRT §7.2).</summary>
public sealed class HostReturnTests
{
    private static readonly HostId _host = HostId.From(Guid.CreateVersion7());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IHO_U_051_Connections_waiting_for_their_host_start_staggered_when_it_is_back()
    {
        await using var h = new ConnectionHarness();
        var away = true;
        h.Host.Configure = c => c.OnStart = away ? (_, _) => throw new HostLinkException() : c.OnStart;
        var c = await h.CreateAsync("C");
        var a = await h.CreateAsync("A");
        var b = await h.CreateAsync("B");
        await h.Manager.ActivateAsync(Ct);
        await h.AdvanceUntilAsync(() => h.Manager.GetStatus(a).RestartCount >= 7 && h.Manager.GetStatus(b).RestartCount >= 7 && h.Manager.GetStatus(c).RestartCount >= 7,
            TimeSpan.FromSeconds(1), "the retries are far apart");
        await h.AdvanceUntilAsync(() => All(h, ConnectionState.Faulted, a, b, c), TimeSpan.FromMilliseconds(100), "all wait");

        away = false;
        h.Host.Ready = _ => _host;
        var back = h.Clock.GetUtcNow();
        var started = h.Host.Created.Count;
        h.Host.RaiseHostReady(_host);
        h.Host.RaiseHostReady(_host); // a status report of the ready host changes nothing
        (await h.WaitForAsync(a, ConnectionState.Connected)).Since.ShouldBe(back);

        // The clock moves to each start and stays there until it happened; polling while it runs on would make a busy machine's start look late.
        await h.RecordedAsync(b);
        await h.RecordedAsync(c);
        h.Clock.Advance(TimeSpan.FromMilliseconds(200));
        (await h.WaitForAsync(b, ConnectionState.Connected)).Since.ShouldBe(back.AddMilliseconds(200));
        await h.RecordedAsync(c);
        h.Manager.GetStatus(c).State.ShouldBe(ConnectionState.Faulted, "C is not due yet");
        h.Clock.Advance(TimeSpan.FromMilliseconds(200));
        (await h.WaitForAsync(c, ConnectionState.Connected)).Since.ShouldBe(back.AddMilliseconds(400));

        // Each reads its inventory now, with a time limit on the same clock: that is over before the long jump.
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 3, because: "all three have read their inventory", ct: Ct);
        await Task.WhenAll(h.RecordedAsync(a), h.RecordedAsync(b), h.RecordedAsync(c));
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await h.RecordedAsync(a);
        h.Host.Created.Count.ShouldBe(started + 3, "the scheduled retries are gone");
        h.Host.Created.Count(x => !x.Disposed).ShouldBe(3);
    }

    [Fact]
    public async Task IHO_U_051_A_connection_that_fails_for_its_own_reason_keeps_its_back_off()
    {
        await using var h = new ConnectionHarness();
        h.Host.Ready = _ => _host;
        h.Host.Configure = c => c.OnStart = (_, _) => throw new InvalidOperationException("wrong password");
        var id = await h.StartedAsync(ConnectionState.Faulted);
        var faulted = h.Manager.GetStatus(id).Since;

        h.Host.RaiseHostReady(_host);
        await h.RecordedAsync(id);
        h.Clock.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
        h.Host.RaiseHostReady(_host);
        await h.RecordedAsync(id);
        h.Host.Created.Count.ShouldBe(1);
        h.Clock.Advance(TimeSpan.FromTicks(1));
        (await h.WaitForAsync(id, ConnectionState.Starting, occurrence: 2)).Since.ShouldBe(faulted.AddSeconds(1));
    }

    [Fact]
    public async Task IHO_U_051_A_host_that_keeps_dropping_causes_no_storm_of_starts()
    {
        await using var h = new ConnectionHarness();
        h.Host.Ready = _ => _host;
        h.Host.Configure = c => c.OnStart = (_, _) => throw new HostLinkException();
        var id = await h.StartedAsync(ConnectionState.Faulted);

        for (var i = 0; i < 600; i++)
        {
            h.Host.RaiseHostReady(_host);
            await h.RecordedAsync(id);

            // A start fails on a thread of its own: the clock waits for it, or a busy machine would see fewer starts in the minute.
            await Eventually.UntilAsync(() => h.Manager.GetStatus(id).State == ConnectionState.Faulted, because: "the start has failed", ct: Ct);
            h.Clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        await h.RecordedAsync(id);

        // In one minute: at most the retries after 1, 2, 4, 8, 16 s and as many starts for the host, each spaced the same way.
        h.Host.Created.Count.ShouldBeInRange(6, 14);
    }

    [Fact]
    public async Task IHO_U_051_A_stopped_connection_stays_stopped_and_one_of_another_host_waits()
    {
        await using var h = new ConnectionHarness();
        h.Host.Configure = c => c.OnStart = (_, _) => throw new HostLinkException();
        var stopped = await h.StartedAsync(ConnectionState.Faulted, "Stopped");
        var other = await h.StartedAsync(ConnectionState.Faulted, "Other");
        (await h.Manager.StopAsync(stopped, Ct)).IsSuccess.ShouldBeTrue();
        var created = h.Host.Created.Count;

        h.Host.Ready = c => c.Id == stopped ? _host : HostId.From(Guid.CreateVersion7());
        h.Host.RaiseHostReady(_host);
        await h.RecordedAsync(stopped);
        await h.RecordedAsync(other);

        h.Host.Created.Count.ShouldBe(created);
        h.Manager.GetStatus(stopped).State.ShouldBe(ConnectionState.Disabled);
        h.Manager.GetStatus(other).State.ShouldBe(ConnectionState.Faulted);
    }

    private static bool All(ConnectionHarness h, ConnectionState state, params ConnectionId[] ids) =>
        ids.All(id => h.Manager.GetStatus(id).State == state);
}
