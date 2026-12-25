using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>How the runtime picks the host of a connection (IHO §4): its HostMode, the package's isolation and the hosts present.</summary>
public sealed class HostResolutionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("inProcessAllowed", false, HostMode.InProcess)]
    [InlineData("inProcessAllowed", true, HostMode.Isolated)]
    [InlineData("isolatedRecommended", false, HostMode.Isolated)]
    [InlineData("isolatedRequired", false, HostMode.Isolated)]
    public async Task IHO_U_026_Default_host_mode_follows_package_isolation(string isolation, bool developmentSigned, HostMode expected)
    {
        await using var h = new ConnectionHarness();
        h.Host.Modes.Add(HostMode.Isolated);
        h.Packages.Isolation = isolation;
        h.Packages.SignedByDevelopmentKey = developmentSigned;

        var created = await h.Manager.CreateAsync(h.NewConnection(), ConnectionHarness.Ctx, Ct);

        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? null : created.Error.Code.Value);
        h.Manager.Get(created.Value).Value.HostMode.ShouldBe(expected);
    }

    [Fact]
    public async Task IHO_U_026_Without_isolated_hosts_connections_run_in_process()
    {
        await using var h = new ConnectionHarness();
        h.Packages.Isolation = "isolatedRecommended";

        var created = await h.Manager.CreateAsync(h.NewConnection(), ConnectionHarness.Ctx, Ct);

        h.Manager.Get(created.Value).Value.HostMode.ShouldBe(HostMode.InProcess);
    }

    [Fact]
    public async Task IHO_U_026_Isolated_required_refuses_in_process_even_with_isolated_hosts()
    {
        await using var h = new ConnectionHarness();
        h.Host.Modes.Add(HostMode.Isolated);
        h.Packages.Isolation = "isolatedRequired";

        var refused = await h.Manager.CreateAsync(h.NewConnection() with { HostMode = HostMode.InProcess }, ConnectionHarness.Ctx, Ct);
        refused.Error.Code.Value.ShouldBe(IntegrationErrors.ConnectionIsolationRequired);

        var explicitIsolated = await h.Manager.CreateAsync(h.NewConnection("Isolated") with { HostMode = HostMode.Isolated }, ConnectionHarness.Ctx, Ct);
        h.Manager.Get(explicitIsolated.Value).Value.HostMode.ShouldBe(HostMode.Isolated);
    }

    [Fact]
    public async Task IHO_U_026_Mode_without_host_is_refused()
    {
        await using var h = new ConnectionHarness();
        h.Host.Modes.Add(HostMode.Isolated);

        var created = await h.Manager.CreateAsync(h.NewConnection() with { HostMode = HostMode.Remote }, ConnectionHarness.Ctx, Ct);

        created.Error.Code.Value.ShouldBe(IntegrationErrors.HostUnavailable);
    }

    [Fact]
    public void IHO_U_026_Router_dispatches_by_host_mode()
    {
        var inProcess = new FakeHost();
        var isolated = new FakeHost();
        isolated.Modes.Clear();
        isolated.Modes.Add(HostMode.Isolated);
        var router = new ConnectionHostRouter([inProcess, isolated]);

        router.Supports(HostMode.InProcess).ShouldBeTrue();
        router.Supports(HostMode.Isolated).ShouldBeTrue();
        router.Supports(HostMode.Remote).ShouldBeFalse();

        router.Create(Connection(HostMode.Isolated)).IsSuccess.ShouldBeTrue();
        router.Create(Connection(HostMode.InProcess)).IsSuccess.ShouldBeTrue();
        isolated.Connections.Single().HostMode.ShouldBe(HostMode.Isolated);
        inProcess.Connections.Single().HostMode.ShouldBe(HostMode.InProcess);
        router.Create(Connection(HostMode.Remote)).Error.Code.Value.ShouldBe(IntegrationErrors.HostUnavailable);
    }

    [Fact]
    public async Task IHO_U_021_Host_crash_loop_faults_the_connection_until_its_instance_is_back()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        var connector = h.Host.Created.Single();

        connector.RaiseHostFaulted("irt.host.crash_loop");
        (await h.WaitForAsync(id, ConnectionState.Faulted)).Reason!.Key.ShouldBe("irt.host.crash_loop");

        // The instance stays: once its host is back it initializes itself again and reports Connected.
        connector.Context.Health.Report(Watchpoint.Integration.Abstractions.Context.ConnectionStatus.Connected);
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        h.Host.Created.Count.ShouldBe(1);
    }

    [Fact]
    public async Task IHO_U_039_A_connection_that_cannot_start_on_its_host_fails_over_when_the_delay_ends_not_at_its_next_retry()
    {
        // Its host is dead since the node started, a backup is connected: retries after 1, 2, 4… s, the last at 63 s, the next at 127 s.
        await using var h = new ConnectionHarness();
        var end = h.Clock.GetUtcNow() + TimeSpan.FromMinutes(2);
        var moved = false;
        h.Host.Due = () => moved ? null : end - h.Clock.GetUtcNow() is { Ticks: > 0 } left ? left : TimeSpan.Zero;
        h.Host.Configure = c =>
        {
            moved = h.Clock.GetUtcNow() >= end;
            c.OnStart = moved ? c.OnStart : (_, _) => throw new InvalidOperationException("host unavailable");
        };
        var id = await h.StartedAsync(ConnectionState.Faulted);
        await RetryUntilAsync(h, id, retries: 6);

        h.Clock.AdvanceTo(end - TimeSpan.FromTicks(1));
        h.Host.Created.Count.ShouldBe(7, "not before the delay ends");
        h.Clock.Advance(TimeSpan.FromTicks(1));
        (await h.WaitForAsync(id, ConnectionState.Connected)).Since.ShouldBe(end);
        h.Host.Created.Count.ShouldBe(8);

        // It reads its inventory now, with a time limit on the same clock: that is over before the long jump.
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "the inventory is read", ct: Ct);

        // The retry that was scheduled is gone: one connector runs.
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await h.RecordedAsync(id);
        h.Host.Created.Count.ShouldBe(8);
        h.Host.Created.Count(c => !c.Disposed).ShouldBe(1);
    }

    [Fact]
    public async Task IHO_U_039_A_connection_fails_over_as_soon_as_a_backup_connects_after_the_delay()
    {
        await using var h = new ConnectionHarness();
        var backup = false;
        h.Host.Due = () => backup && h.Host.Created.Count < 9 ? TimeSpan.Zero : null;
        h.Host.Configure = c => c.OnStart = backup ? c.OnStart : (_, _) => throw new InvalidOperationException("host unavailable");
        var id = await h.StartedAsync(ConnectionState.Faulted);
        await RetryUntilAsync(h, id, retries: 7);

        // The next retry is 128 s away.
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        backup = true;
        var now = h.Clock.GetUtcNow();
        h.Host.RaiseHostChanged();
        (await h.WaitForAsync(id, ConnectionState.Connected)).Since.ShouldBe(now);
        h.Host.Created.Count.ShouldBe(9);
    }

    [Fact]
    public async Task IHO_U_039_A_running_connection_whose_host_goes_away_fails_over_once_or_not_at_all_if_the_host_is_back()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        DateTimeOffset? end = h.Clock.GetUtcNow() + TimeSpan.FromMinutes(2);
        h.Host.Due = () => end is not { } at ? null : at - h.Clock.GetUtcNow() is { Ticks: > 0 } left ? left : TimeSpan.Zero;
        h.Host.RaiseHostChanged();
        await h.RecordedAsync(id);

        // Back just as the delay ends: the connection stays, on the one connector it has.
        h.Clock.AdvanceTo(end!.Value - TimeSpan.FromTicks(1));
        end = null;
        h.Clock.Advance(TimeSpan.FromTicks(1));
        await h.RecordedAsync(id);
        h.Host.Created.ShouldHaveSingleItem().Disposed.ShouldBeFalse();

        // Away for good, with a backup that flaps meanwhile: one new connector at the end of the delay, the old one is disposed.
        end = h.Clock.GetUtcNow() + TimeSpan.FromMinutes(2);
        var due = end.Value;
        h.Host.Configure = _ => end = null;
        for (var i = 0; i < 3; i++)
        {
            h.Host.RaiseHostChanged();
            await h.RecordedAsync(id);
            h.Clock.Advance(TimeSpan.FromSeconds(20));
        }

        h.Clock.AdvanceTo(due - TimeSpan.FromTicks(1));
        await h.RecordedAsync(id);
        h.Host.Created.Count.ShouldBe(1);
        h.Clock.Advance(TimeSpan.FromTicks(1));
        await h.WaitForAsync(id, ConnectionState.Faulted);

        // The start is a zero timer: let the clock fire it.
        await Eventually.UntilAsync(() =>
        {
            h.Clock.Advance(TimeSpan.Zero);
            return h.Host.Created.Count == 2;
        }, because: "started again", ct: TestContext.Current.CancellationToken);
        (await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2)).Since.ShouldBe(due);
        h.Host.Created[0].Disposed.ShouldBeTrue();
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await h.RecordedAsync(id);
        h.Host.Created.Count.ShouldBe(2);
    }

    /// <summary>Lets the connection's first retries (after 1, 2, 4… s) happen and fail.</summary>
    private static async Task RetryUntilAsync(ConnectionHarness h, ConnectionId id, int retries)
    {
        for (var i = 0; i < retries; i++)
        {
            var faulted = await h.WaitForAsync(id, ConnectionState.Faulted, i + 1);
            await h.RecordedAsync(id);
            h.Clock.AdvanceTo(faulted.Since + TimeSpan.FromSeconds(Math.Pow(2, i)));
        }

        await h.WaitForAsync(id, ConnectionState.Faulted, retries + 1);
        await h.RecordedAsync(id);
    }

    private static Connection Connection(HostMode mode) =>
        ConnectionRuntimeTests.TestConnection(ConnectionId.New(), LocationId.New()) with { HostMode = mode };
}
