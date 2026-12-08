using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Contracts;

/// <summary>Errors of the cluster module (spec CLU §12).</summary>
public static class ClusterErrors
{
    /// <summary>The node has no quorum.</summary>
    public const string NoQuorumCode = "cluster.no_quorum";

    /// <summary>The join token is unknown, used or expired.</summary>
    public const string JoinTokenInvalidCode = "cluster.join.token_invalid";

    /// <summary>The node does not exist.</summary>
    public const string NodeNotFoundCode = "cluster.node.not_found";

    /// <summary>The lease is held by another node.</summary>
    public const string LeaseHeldCode = "cluster.lease.held";

    /// <summary>The lease was lost.</summary>
    public const string LeaseLostCode = "cluster.lease.lost";

    /// <summary>A stale fencing token was rejected.</summary>
    public const string StaleTokenCode = "cluster.fence.stale_token";

    /// <summary>The node belongs to another site.</summary>
    public const string SiteMismatchCode = "cluster.site.mismatch";

    /// <summary>Creates <c>cluster.no_quorum</c>.</summary>
    /// <returns>The error.</returns>
    public static Error NoQuorum() => Error.Unavailable(NoQuorumCode);

    /// <summary>Creates <c>cluster.join.token_invalid</c>.</summary>
    /// <returns>The error.</returns>
    public static Error JoinTokenInvalid() => Error.Create(ErrorKind.Forbidden, JoinTokenInvalidCode);

    /// <summary>Creates <c>cluster.node.not_found</c>.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The error.</returns>
    public static Error NodeNotFound(NodeId node) => Error.NotFound(NodeNotFoundCode, ("node", node.Value));

    /// <summary>Creates <c>cluster.lease.held</c>.</summary>
    /// <param name="key">The lease.</param>
    /// <param name="owner">The node holding it.</param>
    /// <returns>The error.</returns>
    public static Error LeaseHeld(LeaseKey key, NodeId owner) => Error.Conflict(LeaseHeldCode, ("key", key.Value), ("owner", owner.Value));

    /// <summary>Creates <c>cluster.lease.lost</c>.</summary>
    /// <param name="key">The lease.</param>
    /// <returns>The error.</returns>
    public static Error LeaseLost(LeaseKey key) => Error.Conflict(LeaseLostCode, ("key", key.Value));

    /// <summary>Creates <c>cluster.fence.stale_token</c>.</summary>
    /// <param name="key">The lease.</param>
    /// <param name="token">The rejected token.</param>
    /// <returns>The error.</returns>
    public static Error StaleToken(LeaseKey key, FencingToken token) => Error.Conflict(StaleTokenCode, ("key", key.Value), ("token", (long)token.Value));

    /// <summary>Creates <c>cluster.site.mismatch</c>.</summary>
    /// <param name="expected">This node's site.</param>
    /// <param name="actual">The cluster's site.</param>
    /// <returns>The error.</returns>
    public static Error SiteMismatch(Guid expected, Guid actual) => Error.Conflict(SiteMismatchCode, ("expected", expected), ("actual", actual));
}
