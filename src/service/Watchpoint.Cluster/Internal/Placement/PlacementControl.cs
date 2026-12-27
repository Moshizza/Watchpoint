using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Internal.Placement;

/// <summary>What people do about the place of work (spec CLU §10, §12): drain a node, move a connection, pin it. Each one is audited.</summary>
internal sealed class PlacementControl(
    PlacementOrders orders, PlacementMoves moves, LeasePlacement placement, OwnershipService ownership, ILeaseManager leases, MembershipService membership, IAuditSink audit,
    TimeProvider time, ILogger logger)
{
    private const int MoveAttempts = 5;

    /// <summary>Orders a node to give all its work away and take none until <see cref="UndrainAsync"/>, also after a restart.</summary>
    /// <param name="node">The node.</param>
    /// <param name="actor">Who orders it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success, <c>cluster.node.not_found</c>, <c>cluster.node.not_active</c>, <c>cluster.node.no_other_active</c> or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result> DrainAsync(NodeId node, Guid actor, CancellationToken ct)
    {
        var done = await orders.ChangeAsync(
            now =>
            {
                var members = membership.Members;
                if (members.FirstOrDefault(m => m.Id == node) is not { } member)
                {
                    return ClusterErrors.NodeNotFound(node);
                }

                if (now.Drains.Any(d => d.Node == node.Value))
                {
                    return now;
                }

                if (member.State != NodeState.Active)
                {
                    return ClusterErrors.NodeNotActive(node, member.State);
                }

                // Asked again when another order was written meanwhile: two orders at once cannot leave no node.
                var others = members.Where(m => m.Id != node && m.State == NodeState.Active && now.Drains.All(d => d.Node != m.Id.Value)).ToList();
                foreach (var role in member.Roles.Where(r => r is NodeRole.Pipeline or NodeRole.Integration).Order())
                {
                    if (!others.Exists(m => m.Roles.Contains(role)))
                    {
                        return ClusterErrors.NoOtherActive(node, role);
                    }
                }

                return now with { Drains = [.. now.Drains, new DrainValue(node.Value, actor, time.GetUtcNow())] };
            },
            ct).ConfigureAwait(false);
        return await DoneAsync(done, "cluster.nodeDrained", "cluster.node", node.Value, actor, null, ct).ConfigureAwait(false);
    }

    /// <summary>Lets a node take work again.</summary>
    /// <param name="node">The node.</param>
    /// <param name="actor">Who orders it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success, <c>cluster.node.not_found</c> or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result> UndrainAsync(NodeId node, Guid actor, CancellationToken ct)
    {
        var done = await orders.ChangeAsync(
            now => now.Drains.Any(d => d.Node == node.Value) ? now with { Drains = [.. now.Drains.Where(d => d.Node != node.Value)] }
                : membership.Members.Any(m => m.Id == node) ? now
                : ClusterErrors.NodeNotFound(node),
            ct).ConfigureAwait(false);
        return await DoneAsync(done, "cluster.nodeUndrained", "cluster.node", node.Value, actor, null, ct).ConfigureAwait(false);
    }

    /// <summary>Moves a connection to a node now, whatever the loads and however long ago it was moved.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="to">The node.</param>
    /// <param name="pin">Whether it is to stay there: a pin that is there already is replaced.</param>
    /// <param name="actor">Who orders it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success once the move is ordered, a not found error, <c>cluster.move.constraint_violation</c> or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result> MoveAsync(ConnectionId connection, NodeId to, bool pin, Guid actor, CancellationToken ct)
    {
        var key = LeaseKey.Connection(connection);
        if (leases.Find(key) is null && !ownership.DeclaredConnections.Contains(connection))
        {
            return ClusterErrors.ConnectionNotFound(connection);
        }

        var members = membership.Members;
        if (members.FirstOrDefault(m => m.Id == to) is not { } target)
        {
            return ClusterErrors.NodeNotFound(to);
        }

        if (target.State != NodeState.Active || orders.IsDrained(to))
        {
            return ClusterErrors.NodeNotActive(to, target.State == NodeState.Active ? NodeState.Draining : target.State);
        }

        if (!placement.CanRun(connection, to, members))
        {
            return ClusterErrors.MoveConstraint(connection, to, "eligibility");
        }

        if (!pin && orders.PinOf(connection) is { } pinned && pinned.Node != to.Value)
        {
            // It would come back at the next look.
            return ClusterErrors.MoveConstraint(connection, to, "pin");
        }

        if (pin)
        {
            var written = await orders.ChangeAsync(
                now => now.Pins.Any(p => p.Connection == connection.Value && p.Node == to.Value) ? now
                    : now with { Pins = [.. now.Pins.Where(p => p.Connection != connection.Value), new PinValue(connection.Value, to.Value, actor, time.GetUtcNow())] },
                ct).ConfigureAwait(false);
            var audited = await DoneAsync(written, "cluster.connectionPinned", "connection", connection.Value, actor, to, ct).ConfigureAwait(false);
            if (!audited.IsSuccess)
            {
                return audited;
            }
        }

        for (var attempt = 1; ; attempt++)
        {
            // Nobody has it: the next one that takes it chooses by the pin and the loads.
            if (ownership.Holder(key) is not { } from || from == to || leases.Find(key) is not { } lease || lease.Owner != from)
            {
                return Result.Success();
            }

            if (moves.Pending(key, lease)?.To == to.Value)
            {
                return Result.Success();
            }

            if (await moves.TryAddAsync([new MoveValue(key.Value, from.Value, to.Value, lease.Token.Value, time.GetUtcNow())], m => m.Key != key.Value, ct).ConfigureAwait(false))
            {
                ClusterLog.MoveOrdered(logger, key.Value, from.Value, to.Value, actor);
                return await DoneAsync(true, "cluster.connectionMoved", "connection", connection.Value, actor, to, ct).ConfigureAwait(false);
            }

            if (attempt == MoveAttempts || !membership.HasQuorum)
            {
                return ClusterErrors.NoQuorum();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), time, ct).ConfigureAwait(false);
            await moves.RefreshAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the pin of a connection away; it stays where it is until the loads call for a move.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="actor">Who orders it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success, also when there was none, or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result> UnpinAsync(ConnectionId connection, Guid actor, CancellationToken ct)
    {
        var done = await orders.ChangeAsync(
            now => now.Pins.Any(p => p.Connection == connection.Value) ? now with { Pins = [.. now.Pins.Where(p => p.Connection != connection.Value)] } : now,
            ct).ConfigureAwait(false);
        return await DoneAsync(done, "cluster.connectionUnpinned", "connection", connection.Value, actor, null, ct).ConfigureAwait(false);
    }

    /// <summary>Audits what was changed; an order that changed nothing is no action.</summary>
    private async Task<Result> DoneAsync(Result<bool> done, string action, string kind, Guid id, Guid actor, NodeId? to, CancellationToken ct)
    {
        if (!done.TryGetValue(out var changed, out var error))
        {
            return error;
        }

        if (changed)
        {
            var name = membership.Members.FirstOrDefault(m => m.Id == (to ?? NodeId.From(id)))?.Name;
            await audit.WriteAsync(
                new AuditRecord(new AuditAction(action), AuditOutcome.Success, AuditActor.User(actor, actor.ToString("D")), [new AuditObjectRef(kind, id)], null,
                    JsonSerializer.SerializeToElement(new { node = to?.Value, name }, JsonSerializerOptions.Web), AuditSeverity.Sensitive),
                ct).ConfigureAwait(false);
        }

        return Result.Success();
    }
}

/// <summary>The pins, whether each one counts now, and whether this node is drained while nobody else works.</summary>
internal sealed class PlacementStatus : IPlacementStatus
{
    private readonly PlacementOrders _orders;
    private readonly LeasePlacement _placement;
    private readonly MembershipService _membership;

    public PlacementStatus(PlacementOrders orders, LeasePlacement placement, MembershipService membership)
    {
        _orders = orders;
        _placement = placement;
        _membership = membership;
        orders.Changed += () => Changed?.Invoke();
        membership.Changed += _ => Changed?.Invoke();
    }

    /// <inheritdoc />
    public event Action? Changed;

    /// <inheritdoc />
    public IReadOnlyList<PinStatus> Pins
    {
        get
        {
            var members = _membership.Members;
            return [.. _orders.Pins.Select(p => new PinStatus(p.Connection, p.Node, p.By, p.At, _placement.CanRun(ConnectionId.From(p.Connection), NodeId.From(p.Node), members)))];
        }
    }

    /// <inheritdoc />
    public bool IsDrained => _membership.State == NodeState.Drained;

    /// <inheritdoc />
    public bool IsDrainedAlone
    {
        get
        {
            if (!IsDrained)
            {
                return false;
            }

            // One on standby does it when no other can (spec CLU §4.6).
            var working = _membership.Members.Where(m => m.State is NodeState.Active or NodeState.Standby && !_orders.IsDrained(m.Id)).ToList();
            return new[] { NodeRole.Pipeline, NodeRole.Integration }.Any(role => !working.Exists(m => m.Roles.Contains(role)));
        }
    }
}
