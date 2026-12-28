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
    private readonly PlacementOrders? _orders;
    private readonly Signal _look = new();
    private readonly Signal _giveAway = new();
    private DateTimeOffset? _drainingSince;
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
        PlacementMoves? moves = null,
        PlacementOrders? orders = null)
    {
        _moves = moves;
        _orders = orders;
        if (moves is not null)
        {
            moves.Changed += Wake;
        }

        if (orders is not null)
        {
            orders.Changed += Wake;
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

    public ulong? PartitionLease(int partition) => TokenAnywhere(LeaseKey.Partition(partition));

    public ulong? ConnectionFence(ConnectionId connection) => TokenAnywhere(LeaseKey.Connection(connection));

    /// <summary>The token of the lease, whichever node holds it; <see cref="CurrentToken"/> is only about this node.</summary>
    private ulong? TokenAnywhere(LeaseKey key) => (_renewer.Find(key)?.Token ?? _leases.Find(key)?.Token)?.Value;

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
        if (!_membership.HasQuorum || (_membership.State is not (NodeState.Active or NodeState.Draining or NodeState.Drained) && !standby)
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

        // One that nobody declares any more is not given away either.
        foreach (var handle in _renewer.Held.ToList())
        {
            if (handle.Key.TryGetConnection(out var connection) && !declared.Contains(connection))
            {
                await _renewer.ReleaseAsync(handle, ct).ConfigureAwait(false);
                Raise(handle.Key, gained: false, token: null);
            }
        }

        if (!MayTakeWork)
        {
            SayCovering(standby);
            return;
        }

        var members = _membership.Members;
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

        SayCovering(standby);
        _failover?.Observe();
    }

    /// <summary>Gets a value indicating whether this node takes work: it is known that nobody ordered to drain it.</summary>
    internal bool MayTakeWork => _orders is null || (_orders.IsRead && !_orders.IsDrained(_membership.Self));

    /// <summary>Raised when this node, on standby, began to work because no other one can (audited by the module).</summary>
    public event Action<DateTimeOffset?>? StandbyTookOver;

    /// <summary>A node on standby that works, or does not any more: said once each time.</summary>
    private void SayCovering(bool standby)
    {
        var covering = standby && _renewer.Held.Any(h => h.IsHeld);
        if (covering == _covering)
        {
            return;
        }

        _covering = covering;
        ClusterLog.StandbyCovers(_logger, covering);
        if (covering)
        {
            StandbyTookOver?.Invoke(_membership.StandbyUntil);
        }
    }

    /// <summary>
    /// On standby (spec CLU §4.6): what a node with a licence can do goes to it, once it has settled. Work nobody else can do stays: a site must not lose its
    /// alarms because of a licence.
    /// </summary>
    private List<LeaseHandle> ToHandBack(IReadOnlyList<NodeInfo> members)
    {
        var now = _time.GetUtcNow();
        List<NodeInfo> others = [.. members.Where(m => m.State == NodeState.Active && m.Id != _membership.Self && !IsDrained(m.Id)
            && !(_membership.AppearedAt(m.Id) is { } appeared && now - appeared < _settings.SettleDelay))];
        return others.Count == 0
            ? []
            : [.. _renewer.Held.Where(h =>
                (h.Key.TryGetPartition(out _) ? NodeRole.Pipeline : h.Key.TryGetConnection(out _) ? NodeRole.Integration : (NodeRole?)null) is not { } needed
                || others.Exists(m => m.Roles.Contains(needed)))];
    }

    /// <summary>Returns whether a node is to be drained.</summary>
    /// <param name="node">The node.</param>
    /// <returns><see langword="true"/> from the order on.</returns>
    internal bool IsDrained(NodeId node) => _orders?.IsDrained(node) == true;

    /// <summary>Looks again at once instead of at the next interval.</summary>
    internal void Wake()
    {
        _look.Set();
        _giveAway.Set();
    }

    /// <summary>
    /// Gives away what has to move (spec CLU §10), several at a time and beside <see cref="ReconcileAsync"/>: a module that hangs does not keep this node from taking
    /// free leases. A node that is drained moves all it has.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when everything due was given away.</returns>
    public async Task HandOverDueAsync(CancellationToken ct)
    {
        if (!_membership.HasQuorum || _orders is { IsRead: false })
        {
            return;
        }

        var draining = IsDrained(_membership.Self);
        if (!draining && _membership.State == NodeState.Standby)
        {
            // Finished first, as in a move.
            await GiveAwayAsync(ToHandBack(_membership.Members), ct).ConfigureAwait(false);
        }

        if (_moves is null)
        {
            return;
        }

        _drainingSince = draining ? _drainingSince ?? _time.GetUtcNow() : null;
        await ShowAsync(draining, ct).ConfigureAwait(false);
        var members = _membership.Members;
        if (draining)
        {
            await PlanDrainAsync(members, ct).ConfigureAwait(false);
        }

        var due = _renewer.Held
            .Where(h => _moves.Pending(h.Key, h.Lease) is { } move && (draining || !move.Drain) && members.Any(m => m.Id.Value == move.To && m.State == NodeState.Active))
            .ToList();
        await GiveAwayAsync(due, ct).ConfigureAwait(false);
        await ShowAsync(draining, ct).ConfigureAwait(false);
        if (draining && due.Count > 0 && _renewer.Held.Count > 0)
        {
            _giveAway.Set();
        }
    }

    /// <summary>Gives pieces of work away, some at a time; what was lost while another one finished needs nothing.</summary>
    private Task GiveAwayAsync(IReadOnlyList<LeaseHandle> handles, CancellationToken ct) =>
        Parallel.ForEachAsync(handles, new ParallelOptions { MaxDegreeOfParallelism = HandoversAtOnce, CancellationToken = ct }, async (handle, token) =>
        {
            if (_renewer.Find(handle.Key) == handle)
            {
                await HandOverAsync(handle, token).ConfigureAwait(false);
            }
        });

    private async Task ShowAsync(bool draining, CancellationToken ct)
    {
        var state = !draining ? NodeState.Active : _renewer.Held.Count > 0 ? NodeState.Draining : NodeState.Drained;
        if (await _membership.ShowAsync(state, ct).ConfigureAwait(false))
        {
            ClusterLog.NodeWorks(_logger, _membership.Self.Value, state);
        }
    }

    /// <summary>
    /// Says where the work of this node goes, as if it were free: to the nodes that take it at once. While there is none everything stays here, a drain never stops
    /// work. Singletons are released: the others ask for them all the time.
    /// </summary>
    private async Task PlanDrainAsync(IReadOnlyList<NodeInfo> members, CancellationToken ct)
    {
        var others = members.Where(m => m.State == NodeState.Active && m.Id != _membership.Self && !IsDrained(m.Id) && _membership.HasSettled(m.Id)).ToList();
        if (others.Count == 0)
        {
            return;
        }

        var held = _renewer.Held.ToList();
        foreach (var handle in held.Where(h => h.Key.Value.StartsWith(LeaseKey.SingletonPrefix, StringComparison.Ordinal)))
        {
            await _renewer.ReleaseAsync(handle, ct).ConfigureAwait(false);
            Raise(handle.Key, gained: false, token: null);
        }

        var proposed = _placement.Propose(
            others, DeclaredConnections, key => _renewer.Find(key) is not { } mine ? Holder(key) ?? _membership.Self : _moves!.Pending(key, mine.Lease) is { } move ? NodeId.From(move.To) : null);
        var now = _time.GetUtcNow();

        // The connections first, while every partition has an owner: a connector that stops then knows of all it reported that it is recorded, and stores its cursor.
        // One that waits for a partition on the move would leave it to the next node to ask for the event again.
        var first = held.Where(h => h.Key.TryGetConnection(out _) && (proposed.ContainsKey(h.Key) || _moves!.Pending(h.Key, h.Lease) is not null)).ToList();
        var moves = (first.Count > 0 ? first : held).Where(h => proposed.ContainsKey(h.Key)).Take(DrainBatch)
            .Select(h => new MoveValue(h.Key.Value, _membership.Self.Value, proposed[h.Key].Value, h.Token.Value, now, Drain: true)).ToList();
        if (moves.Count > 0)
        {
            var keys = moves.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
            await _moves!.TryAddAsync(moves, m => !keys.Contains(m.Key), ct).ConfigureAwait(false);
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
                // With its token: it is still held, a command under way can end.
                Raise(key, gained: false, handle.Token);
            }

            if (work is { } w)
            {
                var time = LimitNow();
                using var limit = new CancellationTokenSource(time, _time);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, ct);
                try
                {
                    await Task.WhenAll(finish.Select(f => f(w, either.Token))).WaitAsync(either.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    ClusterLog.HandoverTimedOut(_logger, key.Value, time.TotalSeconds);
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

    /// <summary>How long the pieces of a drain may take together; those after it get <see cref="LastLimit"/> each.</summary>
    internal static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan LastLimit = TimeSpan.FromSeconds(1);

    private const int HandoversAtOnce = 8;

    /// <summary>The moves of a drain that are ordered at once: they are to be done before they are forgotten.</summary>
    private const int DrainBatch = 100;

    private TimeSpan LimitNow()
    {
        if (_drainingSince is not { } since)
        {
            return HandoverLimit;
        }

        var left = since + DrainLimit - _time.GetUtcNow();
        return left < LastLimit ? LastLimit : left < HandoverLimit ? left : HandoverLimit;
    }

    /// <summary>Reconciles every <see cref="ClusterSettings.RenewInterval"/>, and when a move or an order concerns this node, until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public Task RunAsync(CancellationToken ct) => LoopAsync(_look, ReconcileAsync, ct);

    /// <summary>Gives away what has to move every <see cref="ClusterSettings.RenewInterval"/>, and when a move or an order concerns this node, until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public Task RunHandoversAsync(CancellationToken ct) => LoopAsync(_giveAway, HandOverDueAsync, ct);

    private async Task LoopAsync(Signal signal, Func<CancellationToken, Task> round, CancellationToken ct)
    {
        while (true)
        {
            await signal.WaitAsync(_settings.RenewInterval, _time, ct).ConfigureAwait(false);
            await round(ct).ConfigureAwait(false);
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

    /// <summary>Ends a wait early; one that comes during the round after it is not missed.</summary>
    private sealed class Signal
    {
        private TaskCompletionSource _source = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Set() => Volatile.Read(ref _source).TrySetResult();

        public async Task WaitAsync(TimeSpan interval, TimeProvider time, CancellationToken ct)
        {
            var source = Volatile.Read(ref _source);
            using (var tick = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                await Task.WhenAny(Task.Delay(interval, time, tick.Token), source.Task).ConfigureAwait(false);
                await tick.CancelAsync().ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (source.Task.IsCompleted)
            {
                Volatile.Write(ref _source, new(TaskCreationOptions.RunContinuationsAsynchronously));
            }
        }
    }
}
