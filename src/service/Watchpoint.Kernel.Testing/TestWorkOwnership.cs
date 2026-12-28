using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Kernel.Testing;

/// <summary>A clustered <see cref="IWorkOwnership"/> driven by the test: gain and lose partitions and connections with tokens.</summary>
public sealed class TestWorkOwnership : IWorkOwnership
{
    private readonly Lock _gate = new();
    private readonly List<Func<OwnedWork, CancellationToken, Task>> _finish = [];
    private readonly Dictionary<int, ulong> _partitions = [];
    private readonly Dictionary<ConnectionId, ulong> _connections = [];
    private readonly Dictionary<ConnectionId, ulong> _otherConnections = [];
    private readonly Dictionary<int, ulong> _otherPartitions = [];

    /// <inheritdoc />
    public event Action<WorkOwnershipChange>? Changed;

    /// <inheritdoc />
    public bool IsClustered => true;

    /// <summary>Gets the connections last declared.</summary>
    public IReadOnlyCollection<ConnectionId> Declared { get; private set; } = [];

    /// <summary>Gets the partitions reported as fenced out.</summary>
    public List<int> FencedOut { get; } = [];

    /// <summary>Gains a partition with a token.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="token">The fencing token.</param>
    public void Gain(int partition, ulong token)
    {
        lock (_gate)
        {
            _partitions[partition] = token;
        }

        Changed?.Invoke(new WorkOwnershipChange(OwnedWork.OfPartition(partition), true, token));
    }

    /// <summary>Loses a partition.</summary>
    /// <param name="partition">The partition.</param>
    public void Lose(int partition)
    {
        lock (_gate)
        {
            _partitions.Remove(partition);
        }

        Changed?.Invoke(new WorkOwnershipChange(OwnedWork.OfPartition(partition), false, null));
    }

    /// <summary>Gains a connection with a token.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="token">The fencing token.</param>
    public void Gain(ConnectionId connection, ulong token)
    {
        lock (_gate)
        {
            _connections[connection] = token;
        }

        Changed?.Invoke(new WorkOwnershipChange(OwnedWork.OfConnection(connection), true, token));
    }

    /// <summary>Loses a connection.</summary>
    /// <param name="connection">The connection.</param>
    public void Lose(ConnectionId connection)
    {
        lock (_gate)
        {
            _connections.Remove(connection);
        }

        Changed?.Invoke(new WorkOwnershipChange(OwnedWork.OfConnection(connection), false, null));
    }

    /// <summary>Sets the token of a connection held by another node.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="token">The other node's token.</param>
    public void HeldElsewhere(ConnectionId connection, ulong token)
    {
        lock (_gate)
        {
            _otherConnections[connection] = token;
        }
    }

    /// <summary>Sets the token of a partition held by another node.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="token">The other node's token.</param>
    public void HeldElsewhere(int partition, ulong token)
    {
        lock (_gate)
        {
            _otherPartitions[partition] = token;
        }
    }

    /// <inheritdoc />
    public ulong? PartitionLease(int partition)
    {
        lock (_gate)
        {
            return _partitions.TryGetValue(partition, out var token) ? token
                : _otherPartitions.TryGetValue(partition, out var other) ? other : null;
        }
    }

    /// <inheritdoc />
    public bool OwnsPartition(int partition)
    {
        lock (_gate)
        {
            return _partitions.ContainsKey(partition);
        }
    }

    /// <inheritdoc />
    public ulong? PartitionFence(int partition)
    {
        lock (_gate)
        {
            return _partitions.TryGetValue(partition, out var token) ? token : null;
        }
    }

    /// <inheritdoc />
    public bool OwnsConnection(ConnectionId connection)
    {
        lock (_gate)
        {
            return _connections.ContainsKey(connection);
        }
    }

    /// <inheritdoc />
    public ulong? ConnectionFence(ConnectionId connection)
    {
        lock (_gate)
        {
            return _connections.TryGetValue(connection, out var token) ? token
                : _otherConnections.TryGetValue(connection, out var other) ? other : null;
        }
    }

    /// <inheritdoc />
    public void OnHandover(Func<OwnedWork, CancellationToken, Task> finish) => _finish.Add(finish);

    /// <summary>Gives a partition to another node, as a move does: the modules finish it, then it is lost.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="ct">Ends the finishing.</param>
    /// <returns>A task that completes when the partition is released.</returns>
    public async Task HandOverAsync(int partition, CancellationToken ct)
    {
        await Task.WhenAll(_finish.Select(f => f(OwnedWork.OfPartition(partition), ct))).ConfigureAwait(false);
        Lose(partition);
    }

    /// <summary>Gives a connection to another node, as a move does: it is lost, then the modules finish.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="ct">Ends the finishing.</param>
    /// <returns>A task that completes when the connection is released.</returns>
    public async Task HandOverAsync(ConnectionId connection, CancellationToken ct)
    {
        ulong? held;
        lock (_gate)
        {
            held = _connections.Remove(connection, out var token) ? token : null;
        }

        Changed?.Invoke(new WorkOwnershipChange(OwnedWork.OfConnection(connection), false, held));
        await Task.WhenAll(_finish.Select(f => f(OwnedWork.OfConnection(connection), ct))).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections) => Declared = connections;

    /// <inheritdoc />
    public void ReportFencedOut(int partition)
    {
        lock (_gate)
        {
            FencedOut.Add(partition);
        }

        Lose(partition);
    }
}
