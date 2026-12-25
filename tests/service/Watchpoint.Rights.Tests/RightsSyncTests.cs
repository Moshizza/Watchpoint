using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Adapters;
using Watchpoint.Rights.Internal.Storage;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>What a node of a cluster knows of the rights that other nodes write (spec RGT §11.1).</summary>
[Trait("layer", "U")]
[Trait("spec", "RGT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class RightsSyncTests : IDisposable
{
    private readonly CopyHarness _h = new();
    private readonly RightsSync _sync;
    private readonly RightsRefresher _refresher;

    public RightsSyncTests()
    {
        _sync = Sync(new Ownership(true));
        _refresher = new RightsRefresher(_sync, _h.H.Time, NullLogger<RightsRefresher>.Instance);
    }

    public void Dispose()
    {
        _refresher.Dispose();
        _h.H.Dispose();
    }

    [Fact]
    public async Task RGT_U_128_Only_the_users_whose_grants_differ_are_told_and_only_when_the_revision_moved()
    {
        var (kept, lost) = (_h.H.NewUser(), _h.H.NewUser());
        await _h.H.Persistence.SaveGrantsAsync(kept, [Harness.Grant(kept, "alarms.view")], CopyHarness.Ct);
        await _h.H.Persistence.SaveGrantsAsync(lost, [Harness.Grant(lost, "alarms.view")], CopyHarness.Ct);
        await _sync.ReadAsync(CopyHarness.Ct);
        var told = new List<UserId>();
        _h.H.Store.Changed += (_, e) => told.AddRange(e.Users);

        await _sync.ReadAsync(CopyHarness.Ct);
        told.ShouldBeEmpty();

        await _h.H.Persistence.SaveGrantsAsync(lost, [], CopyHarness.Ct); // as another node does
        _h.H.Store.GetGrants(lost).Count.ShouldBe(1);
        await _sync.ReadAsync(CopyHarness.Ct);

        told.ShouldBe([lost]);
        _h.H.Store.GetGrants(lost).ShouldBeEmpty();
        _h.H.Store.GetGrants(kept).Count.ShouldBe(1);
    }

    [Fact]
    public async Task RGT_U_129_After_a_minute_without_a_read_only_the_operation_side_stays_open()
    {
        var gate = new UnconfirmedRightsGate(_sync);
        await _sync.ReadAsync(CopyHarness.Ct);
        _h.H.Persistence.Failure = new TimeoutException();

        _h.H.Time.Advance(RightsSync.UnconfirmedAfter);
        await _refresher.ReadOnceAsync(CopyHarness.Ct);
        gate.Refusal.ShouldBeNull();

        _h.H.Time.Advance(TimeSpan.FromSeconds(1));
        gate.OperationReadsOnly.ShouldBeTrue();
        gate.Refusal!.Code.Value.ShouldBe(RightsErrors.UnconfirmedCode);

        _h.H.Persistence.Failure = null;
        await _refresher.ReadOnceAsync(CopyHarness.Ct);
        gate.Refusal.ShouldBeNull();
    }

    [Fact]
    public async Task RGT_U_130_A_node_alone_needs_no_further_read()
    {
        var alone = Sync(new Ownership(false));
        await alone.ReadAsync(CopyHarness.Ct);

        _h.H.Time.Advance(TimeSpan.FromDays(1));

        new UnconfirmedRightsGate(alone).Refusal.ShouldBeNull();
    }

    private RightsSync Sync(IWorkOwnership ownership) => new(_h.H.Store, _h.Groups, _h.Copy, _h.H.Persistence, _h.H.Time, ownership);

    private sealed class Ownership(bool clustered) : IWorkOwnership
    {
        public event Action<WorkOwnershipChange>? Changed
        {
            add { }
            remove { }
        }

        public bool IsClustered => clustered;

        public bool OwnsPartition(int partition) => true;

        public ulong? PartitionFence(int partition) => null;

        public bool OwnsConnection(ConnectionId connection) => true;

        public ulong? ConnectionFence(ConnectionId connection) => null;

        public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections)
        {
        }

        public void ReportFencedOut(int partition)
        {
        }
    }
}
