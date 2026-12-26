using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Failover;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Placement;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Cluster.Internal.Ownership;

/// <summary>
/// What this node owns (spec CLU §6): pipeline partitions on nodes with the <see cref="NodeRole.Pipeline"/> role,
/// declared connections on nodes with the <see cref="NodeRole.Integration"/> role, and singletons acquired through the
/// <see cref="ClusterLeaseGate"/>. A free partition or connection lease is acquired at once by its preferred node
/// (<see cref="LeasePlacement"/>), by any other eligible node after <see cref="ClusterSettings.TakeoverGrace"/> (counted from
/// the end of the preferred node's own settle delay when that one has just joined); nothing is
/// acquired before <see cref="ClusterSettings.SettleDelay"/> after this node joined and read the members (the nodes that start
/// with it appear meanwhile; the time of the process start says nothing, opening the buckets can take longer), without quorum
/// or while the node is not <see cref="NodeState.Active"/>. A lease of another node that expired beyond the clock skew
/// allowance is free (failover, spec CLU §7): an unreachable owner is not a candidate, so the proposal goes to a live node.
/// A lease that is held moves only when <see cref="PlacementMoves"/> says so: its owner finishes the work and releases it, the node named takes it at once.
/// </summary>
internal sealed class OwnershipService : IOwnership, IWorkOwnership
{
    private readonly LeaseRenewer _renewer;
    private readonly ILeaseManager _leases;
    private readonly MembershipService _membership;
    private readonly ClusterSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly LeasePlacement _placement;
    private readonly FailoverMonitor? _failover;
    private readonly PlacementMoves? _moves;
    private readonly List<Func<OwnedWork, CancellationToken, Task>> _finish = [];
    private readonly ConcurrentDictionary<string, byte> _leaving = new(StringComparer.Ordinal);
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _freeSince = new(StringComparer.Ordinal);
    private HashSet<ConnectionId> _connections = [];
    private Action<WorkOwnershipChange>? _workChanged;

    public OwnershipService(
        LeaseRenewer renewer,
        ILeaseManager leases,
        MembershipService membership,
        QuorumMonitor quorum,
        ClusterSettings settings,
        TimeProvider time,
        ILogger logger,
        LeasePlacement? placement = null,
        FailoverMonitor? failover = null,
        PlacementMoves? moves = null)
    {
        _moves = moves;
        if (moves is not null)
        {
            moves.Changed += Wake;
        }

        _placement = placement ?? new LeasePlacement(PlacementEngine.Instance);
        _failover = failover;
        _renewer = renewer;
        _leases = leases;
        _membership = membership;
        _settings = settings;
        _time = time;
        _logger = logger;
        renewer.Lost += handle => Raise(handle.Key, gained: false, token: null);
        quorum.Changed += hasQuorum =>
        {
            if (!hasQuorum)
            {
                // Isolated: every owned work stops now (spec CLU §4); the leases expire on their own.
                renewer.DropAll();
            }
        };
    }

    private bool _covering;

    public event Action<OwnershipChange>? Changed;

    event Action<WorkOwnershipChange>? IWorkOwnership.Changed
    {
        add => _workChanged += value;
        remove => _workChanged -= value;
    }

    public bool IsClustered => true;

    public IReadOnlySet<int> OwnedPartitions =>
        _renewer.Held.Where(h => h.IsHeld).Select(h => h.Key.TryGetPartition(out var p) ? p : -1).Where(p => p >= 0).ToHashSet();

    public bool OwnsConnection(ConnectionId id) => LeaseKey.Connection(id) is var key && !_leaving.ContainsKey(key.Value) && _renewer.Find(key) is not null;

    /// <summary>Gets the connections to run in the cluster.</summary>
    internal IReadOnlyCollection<ConnectionId> DeclaredConnections
    {
        get
        {
            lock (_gate)
            {
                return _connections;
            }
        }
    }

    public void OnHandover(Func<OwnedWork, CancellationToken, Task> finish)
    {
        ArgumentNullException.ThrowIfNull(finish);
        lock (_gate)
        {
            _finish.Add(finish);
        }
    }

    public bool IsSingletonOwner(string singleton) => _renewer.Find(LeaseKey.Singleton(singleton)) is not null;

    public FencingToken? CurrentToken(LeaseKey key) => _renewer.Find(key)?.Token;

    public bool OwnsPartition(int partition) => _renewer.Find(LeaseKey.Partition(partition)) is not null;

    public ulong? PartitionFence(int partition) => _renewer.Find(LeaseKey.Partition(partition))?.Token.Value;

    public ulong? ConnectionFence(ConnectionId connection)
    {
        var key = LeaseKey.Connection(connection);
        return (_renewer.Find(key)?.Token ?? _leases.Find(key)?.Token)?.Value;
    }

    public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections)
    {
        ArgumentNullException.ThrowIfNull(connections);
        lock (_gate)
        {
            _connections = [.. connections];
        }
    }

    /// <summary>Raised when a partition writer was fenced out (metric <c>watchpoint.cluster.fence.rejections</c>).</summary>
    public event Action? FencedOut;

    public void ReportFencedOut(int partition)
    {
        FencedOut?.Invoke();
        if (_renewer.Find(LeaseKey.Partition(partition)) is { } handle)
        {
            ClusterLog.StaleToken(_logger, handle.Token.Value, handle.Key.Value);
            handle.Drop();
        }
    }

    /// <summary>Acquires the free leases this node should own and releases the connections no longer declared.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the round is done.</returns>
    public async Task ReconcileAsync(CancellationToken ct)
    {
        var standby = _membership.State == NodeState.Standby;
        if (!_membership.HasQuorum || (_membership.State != NodeState.Active && !standby)
            || _membership.MembersReadAt is not { } readAt || _time.GetUtcNow() - readAt < _settings.SettleDelay)
        {
            return;
        }

        _failover?.Observe();
        HashSet<ConnectionId> declared;
        lock (_gate)
        {
            declared = _connections;
        }

        var members = _membership.Members;
        if (standby)
        {
            await HandBackAsync(members, ct).ConfigureAwait(false);
            members = _membership.Members;
        }

        var proposed = _placement.Propose(members, declared, Holder);
        var pipeline = Eligible(members, NodeRole.Pipeline);
        for (var p = 0; p < Partitioning.PartitionCount; p++)
        {
            await ConsiderAsync(LeaseKey.Partition(p), pipeline, standby, proposed, ct).ConfigureAwait(false);
        }

        var integration = Eligible(members, NodeRole.Integration);
        foreach (var connection in declared)
        {
            await ConsiderAsync(LeaseKey.Connection(connection), integration, standby, proposed, ct).ConfigureAwait(false);
        }

        foreach (var handle in _renewer.Held.ToList())
        {
            if (handle.Key.TryGetConnection(out var connection) && !declared.Contains(connection))
            {
                await _renewer.ReleaseAsync(handle, ct).ConfigureAwait(false);
                Raise(handle.Key, gained: false, token: null);
            }
        }

        // A node on standby that works, or does not any more: said once each time.
        var covering = standby && _renewer.Held.Any(h => h.IsHeld);
        if (covering != _covering)
        {
            _covering = covering;
            ClusterLog.StandbyCovers(_logger, covering);
            if (covering)
            {
                StandbyTookOver?.Invoke(_membership.StandbyUntil);
            }
        }

        _failover?.Observe();
        await GiveAwayAsync(members, ct).ConfigureAwait(false);
    }

    /// <summary>Raised when this node, on standby, began to work because no other one can (audited by the module).</summary>
    public event Action<DateTimeOffset?>? StandbyTookOver;

    /// <summary>
    /// On standby (spec CLU §4.6): what a node with a licence can do goes to it, once it has settled. Work nobody else can do stays: a site must not lose its
    /// alarms because of a licence.
    /// </summary>
    private async Task HandBackAsync(IReadOnlyList<NodeInfo> members, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        List<NodeInfo> others = [.. members.Where(m => m.State == NodeState.Active && m.Id != _membership.Self
            && !(_membership.AppearedAt(m.Id) is { } appeared && now - appeared < _settings.SettleDelay))];
        if (others.Count == 0)
        {
            return;
        }

        foreach (var handle in _renewer.Held.ToList())
        {
            var role = handle.Key.TryGetPartition(out _) ? NodeRole.Pipeline : handle.Key.TryGetConnection(out _) ? NodeRole.Integration : (NodeRole?)null;
            if (role is { } needed && !others.Exists(m => m.Roles.Contains(needed)))
            {
                continue;
            }

            // Finished first, as in a move (§10); what was lost while another one finished needs nothing.
            if (_renewer.Find(handle.Key) == handle)
            {
                await HandOverAsync(handle, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Looks again at once instead of at the next interval.</summary>
    internal void Wake() => Volatile.Read(ref _wake).TrySetResult();

    /// <summary>Gives away the leases that have to move, one after the other.</summary>
    private async Task GiveAwayAsync(IReadOnlyList<NodeInfo> members, CancellationToken ct)
    {
        foreach (var move in _moves?.All.Where(m => m.From == _membership.Self.Value) ?? [])
        {
            var key = new LeaseKey(move.Key);
            if (_renewer.Find(key) is { } handle && _moves!.IsPending(move, handle.Lease) && members.Any(m => m.Id.Value == move.To && m.State == NodeState.Active))
            {
                await HandOverAsync(handle, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Finishes a piece of work and releases it (spec CLU §10): a connection is lost first, so that no command is sent to it any more, and stops; a partition
    /// processes what it took while its lease still lets it write. At the limit the work is given away as it is, which is what a failure does.
    /// </summary>
    private async Task HandOverAsync(LeaseHandle handle, CancellationToken ct)
    {
        var key = handle.Key;
        var started = _time.GetTimestamp();
        var isConnection = key.TryGetConnection(out var connection);
        var work = isConnection ? OwnedWork.OfConnection(connection) : key.TryGetPartition(out var partition) ? OwnedWork.OfPartition(partition) : (OwnedWork?)null;
        List<Func<OwnedWork, CancellationToken, Task>> finish;
        lock (_gate)
        {
            finish = [.. _finish];
        }

        _leaving[key.Value] = 0;
        try
        {
            if (isConnection)
            {
                Raise(key, gained: false, token: null);
            }

            if (work is { } w)
            {
                using var limit = new CancellationTokenSource(HandoverLimit, _time);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, ct);
                try
                {
                    await Task.WhenAll(finish.Select(f => f(w, either.Token))).WaitAsync(either.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    ClusterLog.HandoverTimedOut(_logger, key.Value, HandoverLimit.TotalSeconds);
                }
#pragma warning disable CA1031 // A module that fails must not keep the work from moving: it is lost as after a failure.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    ClusterLog.HandoverFailed(_logger, key.Value, ex);
                }
            }

            await _renewer.ReleaseAsync(handle, ct).ConfigureAwait(false);
            if (!isConnection)
            {
                Raise(key, gained: false, token: null);
            }

            var elapsed = _time.GetElapsedTime(started).TotalMilliseconds;
            ClusterLog.HandedOver(_logger, key.Value, elapsed);
        }
        finally
        {
            _leaving.TryRemove(key.Value, out _);
        }
    }

    /// <summary>How long a piece of work may take to finish before it is given away.</summary>
    internal static readonly TimeSpan HandoverLimit = TimeSpan.FromSeconds(15);

    /// <summary>Reconciles every <see cref="ClusterSettings.RenewInterval"/>, and when a move concerns this node, until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            var wake = Volatile.Read(ref _wake);
            using (var tick = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                await Task.WhenAny(Task.Delay(_settings.RenewInterval, _time, tick.Token), wake.Task).ConfigureAwait(false);
                await tick.CancelAsync().ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (wake.Task.IsCompleted)
            {
                Volatile.Write(ref _wake, new(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            await ReconcileAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Releases every held lease (graceful stop), so that the other nodes take them without waiting for expiry.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the releases were attempted.</returns>
    public async Task ReleaseAllAsync(CancellationToken ct)
    {
        foreach (var handle in _renewer.Held.ToList())
        {
            await _renewer.ReleaseAsync(handle, ct).ConfigureAwait(false);
            Raise(handle.Key, gained: false, token: null);
        }
    }

    /// <summary>Raises a gain for a singleton acquired by the lease gate.</summary>
    internal void SingletonGained(LeaseHandle handle) => Raise(handle.Key, gained: true, handle.Token);

    /// <summary>
    /// The nodes that may own work of a role: active, or joining (a joining node is active after its next heartbeat; counting
    /// it keeps the others from taking the leases it is preferred for while it starts).
    /// </summary>
    private static List<NodeInfo> Eligible(IReadOnlyList<NodeInfo> members, NodeRole role) =>
        [.. members.Where(m => m.State is NodeState.Active or NodeState.Joining && m.Roles.Contains(role))];

    /// <summary>Who holds a lease; a lease of this node that is not held any more, and one that expired beyond the clock skew allowance, is free.</summary>
    internal NodeId? Holder(LeaseKey key) =>
        _renewer.Find(key) is not null ? _membership.Self
        : _leases.Find(key) is { } current && current.Owner != _membership.Self && current.ExpiresAt >= _time.GetUtcNow() - _settings.MaxClockSkew ? current.Owner
        : null;

    private async Task ConsiderAsync(LeaseKey key, List<NodeInfo> candidates, bool standby, IReadOnlyDictionary<LeaseKey, NodeId> proposals, CancellationToken ct)
    {
        // On standby only what is proposed to this node, which is nothing while another one can do it.
        if (_renewer.Find(key) is not null
            || (standby ? !(proposals.TryGetValue(key, out var mine) && mine == _membership.Self) : !candidates.Exists(c => c.Id == _membership.Self)))
        {
            return;
        }

        var now = _time.GetUtcNow();
        if (Holder(key) is not null)
        {
            lock (_gate)
            {
                _freeSince.Remove(key.Value);
            }

            return;
        }

        // A lease that was released to move goes to the node the move names, while that node is there to take it.
        NodeId? proposed = _moves?.Pending(key, null) is { } move && candidates.Exists(c => c.Id.Value == move.To && c.State == NodeState.Active) ? NodeId.From(move.To)
            : proposals.TryGetValue(key, out var to) ? to : null;
        if (proposed != _membership.Self)
        {
            // A node that has just joined acquires nothing during its own settle delay: its grace starts after it.
            var ready = proposed is { } node && _membership.AppearedAt(node) is { } appeared ? appeared + _settings.SettleDelay : DateTimeOffset.MinValue;
            lock (_gate)
            {
                if (!_freeSince.TryGetValue(key.Value, out var since))
                {
                    _freeSince[key.Value] = now;
                    return;
                }

                if (now - (since > ready ? since : ready) < _settings.TakeoverGrace)
                {
                    return;
                }
            }
        }

        var acquired = await _renewer.AcquireAsync(key, ct).ConfigureAwait(false);
        if (acquired.TryGetValue(out var handle, out _))
        {
            lock (_gate)
            {
                _freeSince.Remove(key.Value);
            }

            Raise(key, gained: true, handle.Token);
        }
    }

    private void Raise(LeaseKey key, bool gained, FencingToken? token)
    {
        Changed?.Invoke(new OwnershipChange(key, gained, token));
        if (_workChanged is not { } work)
        {
            return;
        }

        if (key.TryGetPartition(out var partition))
        {
            work(new WorkOwnershipChange(OwnedWork.OfPartition(partition), gained, token?.Value));
        }
        else if (key.TryGetConnection(out var connection))
        {
            work(new WorkOwnershipChange(OwnedWork.OfConnection(connection), gained, token?.Value));
        }
    }
}
