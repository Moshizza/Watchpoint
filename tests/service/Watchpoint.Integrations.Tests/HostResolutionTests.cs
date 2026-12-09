using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Integrations.Tests;

/// <summary>How the runtime picks the host of a connection (IHO §4): its HostMode, the package's isolation and the hosts present.</summary>
public sealed class HostResolutionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("inProcessAllowed", false, HostMode.InProcess)]
    [InlineData("inProcessAllowed", true, HostMode.InProcess)]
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

    private static Connection Connection(HostMode mode) =>
        ConnectionRuntimeTests.TestConnection(ConnectionId.New(), LocationId.New()) with { HostMode = mode };
}
