namespace Watchpoint.Cluster.Contracts;

/// <summary>A node whose event log server the others let in (spec CLU §4.2).</summary>
/// <param name="Id">The node id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Key">The SHA-256 of the public key of its node certificate (SubjectPublicKeyInfo, lower-case hex).</param>
/// <param name="Server">The name of its event log server; the node id unless <c>Nats:ServerName</c> says otherwise.</param>
public sealed record ClusterPeer(Guid Id, string Name, string Key, string Server);

/// <summary>
/// The connections between the event log servers of the cluster (spec CLU §4.2). Implemented by the host, which runs the server of this node: it lets in the
/// servers of the known nodes only, whatever certificates the site CA has issued besides (those of remote integration hosts are signed by it too).
/// </summary>
public interface IClusterPeers
{
    /// <summary>Gets this node, or <see langword="null"/> when its server does not check the keys (no known nodes yet, or a server that is not the node's).</summary>
    ClusterPeer? Self { get; }

    /// <summary>Gets the nodes this node lets in, itself included.</summary>
    IReadOnlyList<ClusterPeer> Known { get; }

    /// <summary>Lets in exactly these nodes, without a restart: the routes of the others are cut. Does nothing when nothing changed;
    /// the certificate of this node counts too, which is renewed in time.</summary>
    /// <param name="peers">The nodes, this one included.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that fails when the server does not take the change; the list of before is then still in force, also after a restart.</returns>
    Task ApplyAsync(IReadOnlyList<ClusterPeer> peers, CancellationToken ct);

    /// <summary>Counts the servers that form the majority of the event log.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number, or <see langword="null"/> when it cannot be found out.</returns>
    Task<int?> CountServersAsync(CancellationToken ct);

    /// <summary>Asks which of the servers that have a part of the event log answer now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Their names, or <see langword="null"/> when that cannot be found out.</returns>
    Task<IReadOnlySet<string>?> ServersAnsweringAsync(CancellationToken ct);

    /// <summary>
    /// Gives the server of this node its part of the event log, once three servers are there (spec CLU §4.5): with two, each would stop the other. They take
    /// turns, because two that are new at the same moment could agree on a leader without the one that has the log.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether it has its part; ask again when not.</returns>
    /// <exception cref="InvalidOperationException">The server was not restarted with it; ask again.</exception>
    Task<bool> TakeLogAsync(CancellationToken ct) => Task.FromResult(true);

    /// <summary>Takes a server that is gone out of the majority: until then it counts as one that does not answer.</summary>
    /// <param name="server">The server name.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether the cluster did it.</returns>
    Task<bool> RemoveServerAsync(string server, CancellationToken ct);
}

/// <summary>Whether the event log servers have a leader (spec CLU §4). Without one, what runs goes on, but nothing that has to read the log anew can start.</summary>
public interface IEventLogLeader
{
    /// <summary>Gets when a leader was last heard of, or <see langword="null"/> while there is one or an election can still be under way.</summary>
    DateTimeOffset? MissingSince { get; }
}

/// <summary>A node that was taken out of the cluster. It still knows every secret of the site it got when it joined.</summary>
/// <param name="Id">The node id.</param>
/// <param name="Name">Its name.</param>
/// <param name="RemovedAt">When.</param>
/// <param name="AcknowledgedAt">When somebody said to know what that means.</param>
public sealed record RemovedNode(Guid Id, string Name, DateTimeOffset RemovedAt, DateTimeOffset? AcknowledgedAt);

/// <summary>A connection that somebody pinned to a node (spec CLU §9).</summary>
/// <param name="Connection">The connection.</param>
/// <param name="Node">The node.</param>
/// <param name="By">Who pinned it.</param>
/// <param name="At">When.</param>
/// <param name="Counts">Whether the connection can run there now: the node works, and has the role, the platform and the remote host. Otherwise it runs elsewhere.</param>
public sealed record PinStatus(Guid Connection, Guid Node, Guid By, DateTimeOffset At, bool Counts);

/// <summary>What people ordered about the place of work.</summary>
public interface IPlacementStatus
{
    /// <summary>Gets the pins.</summary>
    IReadOnlyList<PinStatus> Pins { get; }

    /// <summary>Gets a value indicating whether this node is drained.</summary>
    bool IsDrained { get; }

    /// <summary>
    /// Gets a value indicating whether this node is drained and no other node does the work of the partitions or of the connections: nobody supervises the site then,
    /// until this node is let work again or another one comes back.
    /// </summary>
    bool IsDrainedAlone { get; }

    /// <summary>Raised when one of these may have changed.</summary>
    event Action? Changed;
}

/// <summary>What health shows of the cluster (spec HLT §5).</summary>
public interface IClusterNodesStatus
{
    /// <summary>Gets the removed nodes nobody has acknowledged.</summary>
    IReadOnlyList<RemovedNode> Unacknowledged { get; }

    /// <summary>Counts the servers that form the majority of the event log.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number, or <see langword="null"/> when it cannot be found out.</returns>
    Task<int?> CountServersAsync(CancellationToken ct);
}
