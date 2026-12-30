using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Cluster.Internal.Placement;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Internal.Membership;

/// <summary>
/// Takes a node that has left, or does not answer, out of the cluster (spec CLU §4.2): the others let its server in no more, it counts no more for the
/// majority, and it is no member any more. What it learned when it joined it still knows.
/// </summary>
internal sealed class NodeRemoval(PeerDirectory peers, IClusterPeers? link, MembershipService membership, IClusterKv members, IAuditSink audit, ILogger logger, PlacementOrders? orders = null, IEventLogCopies? copies = null)
{
    /// <summary>Removes a node.</summary>
    /// <param name="node">The node.</param>
    /// <param name="actor">Who removes it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>
    /// Whether it is out of the majority of the event log too, <c>cluster.node.not_found</c>, <c>cluster.node.not_drained</c> while it works,
    /// <c>cluster.node.no_majority_without</c>, <c>cluster.node.only_copy</c>, or <c>cluster.no_quorum</c>. It can be asked again.
    /// </returns>
    public async Task<Result<bool>> RemoveAsync(NodeId node, Guid actor, CancellationToken ct)
    {
        var member = membership.Members.FirstOrDefault(m => m.Id == node);
        var known = peers.Peers.FirstOrDefault(p => p.Id == node.Value);
        if (member is null && known is null && peers.Removed.All(r => r.Id != node.Value))
        {
            return ClusterErrors.NodeNotFound(node);
        }

        if (node == membership.Self || member is { State: not (NodeState.Left or NodeState.Unreachable) })
        {
            return ClusterErrors.NodeNotDrained(node);
        }

        var name = member?.Name ?? known?.Name ?? node.Value.ToString("D");
        var server = peers.ServerOf(node.Value);
        if (await MajorityWithoutAsync(name, server, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var removed = await peers.RemoveAsync(node.Value, name, actor, ct).ConfigureAwait(false);
        if (!removed.IsSuccess)
        {
            return removed.Error;
        }

        var counted = link is not null && await link.RemoveServerAsync(server, ct).ConfigureAwait(false);
        try
        {
            var key = MembershipService.Key(node);
            if (await members.GetAsync(key, ct).ConfigureAwait(false) is { Deleted: false } entry)
            {
                await members.DeleteAsync(key, entry.Revision, ct).ConfigureAwait(false);
            }
        }
        catch (KvConflictException)
        {
            // It has just written a heartbeat, its last one: nobody lets it in any more, and it will be shown as unreachable.
        }
        catch (KvUnavailableException)
        {
            return ClusterErrors.NoQuorum();
        }

        if (orders?.IsDrained(node) == true)
        {
            // An order that is left names nobody: no reason to say that the removal failed.
            await orders.ChangeAsync(now => now with { Drains = [.. now.Drains.Where(d => d.Node != node.Value)] }, ct).ConfigureAwait(false);
        }

        await audit.WriteAsync(new AuditRecord(new AuditAction("cluster.nodeRemoved"), AuditOutcome.Success, AuditActor.User(actor, actor.ToString("D")),
            [new AuditObjectRef("cluster.node", node.Value)], null, JsonSerializer.SerializeToElement(new { name, server, outOfMajority = counted }, JsonSerializerOptions.Web),
            AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        ClusterLog.NodeRemoved(logger, node.Value, name, counted);
        return counted;
    }

    /// <summary>
    /// Before anything changes: do enough of the others answer, and have they all of the event log? A server that has left may still count and answer, and then taking it out can leave too few.
    /// </summary>
    private async Task<Error?> MajorityWithoutAsync(string name, string server, CancellationToken ct)
    {
        if (link?.Self is null)
        {
            return null;
        }

        if (await link.CountServersAsync(ct).ConfigureAwait(false) is not { } servers || await link.ServersAnsweringAsync(ct).ConfigureAwait(false) is not { } answering)
        {
            return ClusterErrors.NoQuorum();
        }

        var remaining = Math.Max(1, servers - 1);
        var needed = (remaining / 2) + 1;
        var others = answering.Count(s => s != server);
        if (others < needed)
        {
            return ClusterErrors.NoMajorityWithout(name, others, needed);
        }

        // What no other server has complete would be lost with it. Nobody can say so without a count: it is counted again within seconds.
        return copies is null ? null
            : copies.Latest is not { } now ? ClusterErrors.NoQuorum()
            : now.Copies.Any(c => c.Complete.All(s => s == server)) ? ClusterErrors.OnlyCopy(name) : null;
    }

    /// <summary>Somebody knows that a removed node still has the secrets of the site.</summary>
    /// <param name="node">The node.</param>
    /// <param name="actor">Who.</param>
    /// <param name="reason">Why it may be: what was changed, or why nothing needs to be.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success, <c>cluster.node.not_found</c> or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result> AcknowledgeAsync(NodeId node, Guid actor, string reason, CancellationToken ct)
    {
        var done = await peers.AcknowledgeAsync(node.Value, ct).ConfigureAwait(false);
        if (done.IsSuccess)
        {
            await audit.WriteAsync(new AuditRecord(new AuditAction("cluster.removedNodeAcknowledged"), AuditOutcome.Success, AuditActor.User(actor, actor.ToString("D")),
                [new AuditObjectRef("cluster.node", node.Value)], reason, null, AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        }

        return done;
    }
}
