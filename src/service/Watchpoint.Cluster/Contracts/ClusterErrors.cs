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

    /// <summary>Too many requests to join from one address.</summary>
    public const string JoinRateLimitedCode = "cluster.join.rate_limited";

    /// <summary>The cluster would have two nodes and no witness, and nobody accepted that.</summary>
    public const string NoWitnessCode = "cluster.join.no_witness";

    /// <summary>A node with this id or name is a member already.</summary>
    public const string NodeExistsCode = "cluster.join.node_exists";

    /// <summary>The database is set to an address only this machine reaches.</summary>
    public const string DatabaseLocalCode = "cluster.join.database_local";

    /// <summary>The event log of this node is not the one of a cluster (yet): no other server can join it.</summary>
    public const string LogAloneCode = "cluster.join.log_alone";

    /// <summary>A node of this cluster is without a licence for longer than its time: no other one joins before that is settled.</summary>
    public const string NotLicensedCode = "cluster.join.not_licensed";

    /// <summary>The nodes run versions that do not work together.</summary>
    public const string VersionIncompatibleCode = "cluster.version.incompatible";

    /// <summary>This node is not in a cluster (<c>Cluster:Enabled</c>).</summary>
    public const string DisabledCode = "cluster.disabled";

    /// <summary>The node still works: it must leave first.</summary>
    public const string NodeNotDrainedCode = "cluster.node.not_drained";

    /// <summary>The node does not work: it is drained, does not answer or has left.</summary>
    public const string NodeNotActiveCode = "cluster.node.not_active";

    /// <summary>No other active node could take the work.</summary>
    public const string NoOtherActiveCode = "cluster.node.no_other_active";

    /// <summary>The cluster runs no such connection.</summary>
    public const string ConnectionNotFoundCode = "cluster.connection.not_found";

    /// <summary>The connection cannot run on that node.</summary>
    public const string MoveConstraintCode = "cluster.move.constraint_violation";

    /// <summary>Without the node too few event log servers would answer for a majority.</summary>
    public const string NoMajorityWithoutCode = "cluster.node.no_majority_without";

    /// <summary>The server of the node has the only complete copy of a part of the event log.</summary>
    public const string OnlyCopyCode = "cluster.node.only_copy";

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

    /// <summary>Creates <c>cluster.join.rate_limited</c>.</summary>
    /// <param name="retryAfterSeconds">When to try again.</param>
    /// <returns>The error.</returns>
    public static Error JoinRateLimited(int retryAfterSeconds) => Error.Create(ErrorKind.TooManyRequests, JoinRateLimitedCode, ("retryAfterSeconds", retryAfterSeconds));

    /// <summary>Creates <c>cluster.join.no_witness</c>.</summary>
    /// <returns>The error.</returns>
    public static Error NoWitness() => Error.Conflict(NoWitnessCode);

    /// <summary>Creates <c>cluster.join.node_exists</c>.</summary>
    /// <param name="name">The name of the member.</param>
    /// <returns>The error.</returns>
    public static Error NodeExists(string name) => Error.Conflict(NodeExistsCode, ("name", name));

    /// <summary>Creates <c>cluster.join.database_local</c>.</summary>
    /// <param name="database">The key of the database.</param>
    /// <returns>The error.</returns>
    public static Error DatabaseLocal(string database) => Error.Conflict(DatabaseLocalCode, ("database", database));

    /// <summary>Creates <c>cluster.join.log_alone</c>.</summary>
    /// <returns>The error.</returns>
    public static Error LogAlone() => Error.Conflict(LogAloneCode);

    /// <summary>Creates <c>cluster.join.not_licensed</c>.</summary>
    /// <param name="node">The name of the node without a licence.</param>
    /// <returns>The error.</returns>
    public static Error NotLicensed(string node) => Error.Conflict(NotLicensedCode, ("node", node));

    /// <summary>Creates <c>cluster.version.incompatible</c>.</summary>
    /// <param name="expected">The version of the cluster.</param>
    /// <param name="actual">The version of the node.</param>
    /// <returns>The error.</returns>
    public static Error VersionIncompatible(string expected, string actual) => Error.Conflict(VersionIncompatibleCode, ("expected", expected), ("actual", actual));

    /// <summary>Creates <c>cluster.disabled</c>.</summary>
    /// <returns>The error.</returns>
    public static Error Disabled() => Error.Conflict(DisabledCode);

    /// <summary>Creates <c>cluster.node.not_found</c>.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The error.</returns>
    public static Error NodeNotFound(NodeId node) => Error.NotFound(NodeNotFoundCode, ("node", node.Value));

    /// <summary>Creates <c>cluster.node.not_drained</c>.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The error.</returns>
    public static Error NodeNotDrained(NodeId node) => Error.Conflict(NodeNotDrainedCode, ("node", node.Value));

    /// <summary>Creates <c>cluster.node.not_active</c>.</summary>
    /// <param name="node">The node.</param>
    /// <param name="state">Its state.</param>
    /// <returns>The error.</returns>
    public static Error NodeNotActive(NodeId node, NodeState state) => Error.Conflict(NodeNotActiveCode, ("node", node.Value), ("state", state.ToString().ToLowerInvariant()));

    /// <summary>Creates <c>cluster.node.no_other_active</c>.</summary>
    /// <param name="node">The node to drain.</param>
    /// <param name="role">The role no other active node has.</param>
    /// <returns>The error.</returns>
    public static Error NoOtherActive(NodeId node, NodeRole role) => Error.Conflict(NoOtherActiveCode, ("node", node.Value), ("role", role.ToString().ToLowerInvariant()));

    /// <summary>Creates <c>cluster.connection.not_found</c>.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The error.</returns>
    public static Error ConnectionNotFound(ConnectionId connection) => Error.NotFound(ConnectionNotFoundCode, ("connection", connection.Value));

    /// <summary>Creates <c>cluster.move.constraint_violation</c>.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="node">The node it cannot go to.</param>
    /// <param name="reason"><c>eligibility</c> (role, platforms, remote host) or <c>pin</c> (it is pinned to another node).</param>
    /// <returns>The error.</returns>
    public static Error MoveConstraint(ConnectionId connection, NodeId node, string reason) =>
        Error.Conflict(MoveConstraintCode, ("connection", connection.Value), ("node", node.Value), ("reason", reason));

    /// <summary>Creates <c>cluster.node.no_majority_without</c>.</summary>
    /// <param name="name">The node.</param>
    /// <param name="answering">How many other servers answer.</param>
    /// <param name="needed">How many must.</param>
    /// <returns>The error.</returns>
    public static Error NoMajorityWithout(string name, int answering, int needed) =>
        Error.Conflict(NoMajorityWithoutCode, ("name", name), ("answering", answering), ("needed", needed));

    /// <summary>Creates <c>cluster.node.only_copy</c>.</summary>
    /// <param name="name">The node.</param>
    /// <returns>The error.</returns>
    public static Error OnlyCopy(string name) => Error.Conflict(OnlyCopyCode, ("name", name));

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
