using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Cluster.Internal.Failover;

/// <summary>A failover seen through: every partition and connection lease of a lost owner is held elsewhere or gone.</summary>
/// <param name="Owner">The node whose leases expired.</param>
/// <param name="Partitions">The partitions it held.</param>
/// <param name="Connections">The connections it held.</param>
/// <param name="Elapsed">From the owner's last renewal to the last lease taken over (spec CLU §7 target: &lt; 30 s p95).</param>
internal sealed record FailoverCompleted(NodeId Owner, int Partitions, int Connections, TimeSpan Elapsed);

/// <summary>
/// Detects failovers in the watched lease cache (spec CLU §7 step 1). A node shown <see cref="NodeState.Unreachable"/>
/// (after <see cref="ClusterSettings.UnreachableAfter"/>, before its leases can expire) or holding a partition or connection
/// lease that expired beyond the clock skew allowance is lost: its partition and connection leases form one failover, which
/// completes when none of them is still that node's lease with the same token (taken over, released, or re-acquired with a
/// new token after it came back). A node that is reachable again with none of its leases expired was only slow: its
/// failover is dropped. Every node tracks failovers; the active member with the lowest id reports them (log 3520, metric
/// <c>watchpoint.cluster.failover.duration</c>), so that one failover is counted once.
/// </summary>
internal sealed class FailoverMonitor
{
    private readonly ILeaseManager _leases;
    private readonly IClusterMembership _membership;
    private readonly ClusterSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<NodeId, Tracked> _active = [];

    public FailoverMonitor(ILeaseManager leases, IClusterMembership membership, ClusterSettings settings, TimeProvider time, ILogger logger)
    {
        _leases = leases;
        _membership = membership;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    /// <summary>Raised on the reporting node when a failover completed.</summary>
    public event Action<FailoverCompleted>? Completed;

    /// <summary>Gets the owners whose failover is in progress.</summary>
    public IReadOnlyCollection<NodeId> InProgress
    {
        get
        {
            lock (_gate)
            {
                return [.. _active.Keys];
            }
        }
    }

    /// <summary>Looks for lost owners and completed failovers in the watched cache (each ownership round, before and after acquiring).</summary>
    public void Observe()
    {
        var now = _time.GetUtcNow();
        var self = _membership.Self;
        var expiredBefore = now - _settings.MaxClockSkew;
        var states = _membership.Members.ToDictionary(m => m.Id, m => m.State);
        var leases = _leases.List(string.Empty).Where(l => l.Owner != self && l.Owner != default && IsWork(l.Key)).ToList();
        var lost = new HashSet<NodeId>(states.Where(s => s.Value == NodeState.Unreachable && s.Key != self).Select(s => s.Key));
        lost.UnionWith(leases.Where(l => l.ExpiresAt < expiredBefore).Select(l => l.Owner));
        List<FailoverCompleted> completed = [];
        lock (_gate)
        {
            foreach (var lease in leases.Where(l => lost.Contains(l.Owner)))
            {
                if (!_active.TryGetValue(lease.Owner, out var tracked))
                {
                    _active[lease.Owner] = tracked = new Tracked();
                }

                var ttl = lease.Ttl > TimeSpan.Zero ? lease.Ttl : _settings.LeaseTtl;
                var lastRenewal = lease.ExpiresAt - ttl;
                if (lastRenewal < tracked.Since)
                {
                    tracked.Since = lastRenewal;
                }

                tracked.Keys.TryAdd(lease.Key, lease.Token);
            }

            foreach (var (owner, tracked) in _active.ToList())
            {
                var remaining = tracked.Keys
                    .Select(entry => _leases.Find(entry.Key) is { } current && current.Owner == owner && current.Token == entry.Value ? current : null)
                    .OfType<Lease>()
                    .ToList();
                if (remaining.Count > 0)
                {
                    if (states.GetValueOrDefault(owner) is NodeState.Active or NodeState.Joining or NodeState.Standby && remaining.TrueForAll(l => l.ExpiresAt >= expiredBefore))
                    {
                        _active.Remove(owner); // only slow: back before any lease expired
                    }

                    continue;
                }

                _active.Remove(owner);
                var partitions = tracked.Keys.Keys.Count(k => k.TryGetPartition(out _));
                completed.Add(new FailoverCompleted(owner, partitions, tracked.Keys.Count - partitions, now - tracked.Since));
            }
        }

        foreach (var failover in completed)
        {
            if (IsReporter(failover.Owner))
            {
                ClusterLog.FailoverCompleted(_logger, failover.Partitions, failover.Connections, (long)failover.Elapsed.TotalMilliseconds);
                Completed?.Invoke(failover);
            }
        }
    }

    private static bool IsWork(LeaseKey key) => key.TryGetPartition(out _) || key.TryGetConnection(out _);

    private bool IsReporter(NodeId failed)
    {
        var reporter = _membership.Members
            .Where(m => m.State is NodeState.Active or NodeState.Standby && m.Id != failed)
            .Select(m => m.Id.Value)
            .DefaultIfEmpty(_membership.Self.Value)
            .Min();
        return reporter == _membership.Self.Value;
    }

    private sealed class Tracked
    {
        public DateTimeOffset Since { get; set; } = DateTimeOffset.MaxValue;

        public Dictionary<LeaseKey, FencingToken> Keys { get; } = [];
    }
}
