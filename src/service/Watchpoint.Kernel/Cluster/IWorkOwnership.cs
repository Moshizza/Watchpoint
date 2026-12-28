using Watchpoint.Kernel.Ids;

namespace Watchpoint.Kernel.Cluster;

/// <summary>A unit of work owned by one node of a cluster (spec K §6.1, CLU §6).</summary>
/// <param name="Partition">The pipeline partition, or -1 for a connection.</param>
/// <param name="Connection">The connection, or default for a partition.</param>
public readonly record struct OwnedWork(int Partition, ConnectionId Connection)
{
    /// <summary>Gets a value indicating whether this is a pipeline partition.</summary>
    public bool IsPartition => Partition >= 0;

    /// <summary>Creates the work of a partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The work.</returns>
    public static OwnedWork OfPartition(int partition) => new(partition, default);

    /// <summary>Creates the work of a connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The work.</returns>
    public static OwnedWork OfConnection(ConnectionId connection) => new(-1, connection);
}

/// <summary>A change of what this node owns.</summary>
/// <param name="Work">The work.</param>
/// <param name="Gained">Whether it was gained (otherwise lost).</param>
/// <param name="Fence">
/// The fencing token of a gained lease. On a loss <see langword="null"/>, or the token of the lease that is still held while the work is handed over: there is time to
/// finish what is under way (<see cref="IWorkOwnership.OnHandover"/>).
/// </param>
public sealed record WorkOwnershipChange(OwnedWork Work, bool Gained, ulong? Fence);

/// <summary>
/// Which pipeline partitions and connections this node runs, with their fencing tokens (spec K §6.1, CLU §5–§6). Modules
/// that own such work (PIP partition workers and writer, IRT connections, CMD dispatch) depend only on this interface;
/// the cluster module implements it with its leases, and a single node registers <see cref="SingleNodeWorkOwnership"/>,
/// which owns everything without fences.
/// </summary>
public interface IWorkOwnership
{
    /// <summary>Gets a value indicating whether ownership is decided by a cluster (fences apply).</summary>
    bool IsClustered { get; }

    /// <summary>Returns whether this node owns a partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns><see langword="true"/> when owned.</returns>
    bool OwnsPartition(int partition);

    /// <summary>Returns the fencing token of an owned partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The token; <see langword="null"/> on a single node or when not owned.</returns>
    ulong? PartitionFence(int partition);

    /// <summary>Returns the fencing token of the current lease of a partition, whichever node holds it.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The token; <see langword="null"/> on a single node or when nobody is known to hold the partition.</returns>
    ulong? PartitionLease(int partition) => PartitionFence(partition);

    /// <summary>Returns whether this node runs a connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns><see langword="true"/> when owned.</returns>
    bool OwnsConnection(ConnectionId connection);

    /// <summary>Returns the fencing token of the current lease of a connection, whichever node holds it.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The token; <see langword="null"/> on a single node or when nobody holds the connection.</returns>
    ulong? ConnectionFence(ConnectionId connection);

    /// <summary>Tells which connections exist and are enabled, so that the cluster places them on nodes.</summary>
    /// <param name="connections">The enabled connections.</param>
    void DeclareConnections(IReadOnlyCollection<ConnectionId> connections);

    /// <summary>Reports that a write of a partition was fenced out by a newer owner: the partition is given up at once.</summary>
    /// <param name="partition">The partition.</param>
    void ReportFencedOut(int partition);

    /// <summary>Raised when work is gained or lost.</summary>
    event Action<WorkOwnershipChange>? Changed;

    /// <summary>
    /// Adds what a module does before this node gives work to another one that waits for it (spec CLU §10): finish what was taken and stop. The work is
    /// released when the task ends, or after a limit. For a partition the call comes first and <see cref="Changed"/> after the release, so that what is
    /// queued can still be written; for a connection <see cref="Changed"/> comes first and the call waits for the stop it began. Work that is lost
    /// otherwise (a node that dies, a fence) is not finished: there is no call.
    /// </summary>
    /// <param name="finish">Finishes the work; cancelled at the limit.</param>
    void OnHandover(Func<OwnedWork, CancellationToken, Task> finish)
    {
        ArgumentNullException.ThrowIfNull(finish);
    }
}

/// <summary>The ownership of a single node (M1, hosts without the cluster module): everything is owned, nothing is fenced.</summary>
public sealed class SingleNodeWorkOwnership : IWorkOwnership
{
    /// <inheritdoc />
    public bool IsClustered => false;

    /// <inheritdoc />
    public bool OwnsPartition(int partition) => true;

    /// <inheritdoc />
    public ulong? PartitionFence(int partition) => null;

    /// <inheritdoc />
    public bool OwnsConnection(ConnectionId connection) => true;

    /// <inheritdoc />
    public ulong? ConnectionFence(ConnectionId connection) => null;

    /// <inheritdoc />
    public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections)
    {
    }

    /// <inheritdoc />
    public void ReportFencedOut(int partition)
    {
    }

    /// <inheritdoc />
    public event Action<WorkOwnershipChange>? Changed
    {
        add { }
        remove { }
    }
}
