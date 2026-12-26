using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Cluster.Internal.Leases;

/// <summary>
/// The Kernel <see cref="ILeaseGate"/> of a cluster (spec K §6.1, CLU §5): the lease <c>name</c> is the singleton lease
/// <c>singleton.&lt;name&gt;</c>. <see cref="WaitUntilHeldAsync"/> returns once this node acquired it; the returned token
/// is cancelled when the lease is lost (taken, local deadline, quorum loss). While another node holds it the gate retries
/// every renewal interval, which takes the lease within the TTL plus skew of its owner's failure.
/// </summary>
internal sealed class ClusterLeaseGate(
    LeaseRenewer renewer,
    ILeaseManager leases,
    MembershipService membership,
    OwnershipService ownership,
    ClusterSettings settings,
    TimeProvider time) : ILeaseGate
{
    public async ValueTask<CancellationToken> WaitUntilHeldAsync(string lease, CancellationToken ct)
    {
        var key = LeaseKey.Singleton(lease);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (renewer.Find(key) is { } held)
            {
                return held.Lost;
            }

            var other = leases.Find(key);
            var free = other is null || other.Owner == membership.Self || other.ExpiresAt < time.GetUtcNow() - settings.MaxClockSkew;
            if (free && membership.HasQuorum && (membership.State == NodeState.Active || IsOnlyOne()) && ownership.MayTakeWork)
            {
                var acquired = await renewer.AcquireAsync(key, ct).ConfigureAwait(false);
                if (acquired.TryGetValue(out var handle, out _))
                {
                    ownership.SingletonGained(handle);
                    return handle.Lost;
                }
            }

            await Task.Delay(settings.RenewInterval, time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>On standby and no node with a licence is there (spec CLU §4.6).</summary>
    private bool IsOnlyOne() => membership.State == NodeState.Standby && !membership.Members.Any(m => m.State is NodeState.Active or NodeState.Joining);
}
