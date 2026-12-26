using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Cluster.Internal.Placement;

/// <summary>
/// Decides the moves (spec CLU §9) on the node that holds the singleton <c>cluster.rebalance</c>: every <see cref="RebalanceSettings.Interval"/>, and as soon as
/// a node joined, left or changed. It waits while work is free or a move is under way, so that a failover ends first.
/// </summary>
internal sealed class Rebalancer
{
    /// <summary>The singleton.</summary>
    public const string Singleton = "cluster.rebalance";

    private readonly PlacementMoves _moves;
    private readonly IPlacementEngine _engine;
    private readonly LeasePlacement _placement;
    private readonly ILeaseManager _leases;
    private readonly MembershipService _membership;
    private readonly OwnershipService _ownership;
    private readonly ClusterSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private DateTimeOffset? _balancedAt;
    private volatile bool _due = true;

    public Rebalancer(PlacementMoves moves, IPlacementEngine engine, LeasePlacement placement, ILeaseManager leases, MembershipService membership, OwnershipService ownership,
        ClusterSettings settings, TimeProvider time, ILogger logger)
    {
        _moves = moves;
        _engine = engine;
        _placement = placement;
        _leases = leases;
        _membership = membership;
        _ownership = ownership;
        _settings = settings;
        _time = time;
        _logger = logger;
        membership.Changed += _ => _due = true;
    }

    /// <summary>Looks once, and writes the moves that are needed now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of moves written.</returns>
    public async Task<int> CheckAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var rules = _settings.Rebalance;
        if (!rules.Enabled || !_membership.HasQuorum || (!_due && _balancedAt is { } at && now - at < rules.Interval))
        {
            return 0;
        }

        var left = rules.MaxMovesPerMinute - _moves.All.Count(m => now - m.At < TimeSpan.FromMinutes(1));
        if (left <= 0 || _moves.All.Any(m => _moves.IsPending(m, _leases.Find(new LeaseKey(m.Key)))))
        {
            return 0;
        }

        // A node that has just joined takes nothing during its settle delay (§6): what moved to it would wait there.
        var nodes = _membership.Members.Where(m => m.State == NodeState.Active).ToList();
        if (nodes.Exists(n => _membership.AppearedAt(n.Id) is { } appeared && now - appeared < _settings.SettleDelay + _settings.HeartbeatInterval + _settings.HeartbeatInterval))
        {
            return 0;
        }

        // From here on a change of the members counts for the next look.
        _due = false;
        var work = new List<PlacedWork>();
        foreach (var (constraint, weight) in _placement.Describe(_ownership.DeclaredConnections))
        {
            if (_ownership.Holder(constraint.Key) is not { } owner)
            {
                _due = true;
                return 0;
            }

            work.Add(new PlacedWork(constraint, weight, owner, !_moves.All.Any(m => m.Key == constraint.Key.Value && now - m.At < rules.Rest)));
        }

        var moves = _engine.Rebalance(new PlacementSnapshot(nodes, work, rules.Threshold, left, rules.MaxBacklog));
        if (moves.Count == 0)
        {
            _balancedAt = now;
            return 0;
        }

        // Whatever comes of it, look again: there may be more to move, or somebody else wrote.
        _due = true;
        var values = moves.Select(m => (Move: m, Lease: _leases.Find(m.Key))).Where(m => m.Lease?.Owner == m.Move.From)
            .Select(m => new MoveValue(m.Move.Key.Value, m.Move.From.Value, m.Move.To.Value, m.Lease!.Token.Value, now)).ToList();
        if (values.Count == 0 || !await _moves.TryAddAsync(values, now - rules.Rest, ct).ConfigureAwait(false))
        {
            return 0;
        }

        foreach (var move in values)
        {
            ClusterLog.MoveDecided(_logger, move.Key, move.From, move.To);
        }

        return values.Count;
    }

    /// <summary>Looks regularly while this node holds the singleton, until cancelled.</summary>
    /// <param name="gate">The singletons.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task RunAsync(ILeaseGate gate, CancellationToken ct)
    {
        while (true)
        {
            var held = await gate.WaitUntilHeldAsync(Singleton, ct).ConfigureAwait(false);
            _due = true;
            while (!held.IsCancellationRequested)
            {
                await CheckAsync(ct).ConfigureAwait(false);
                await Task.Delay(_settings.HeartbeatInterval, _time, ct).ConfigureAwait(false);
            }
        }
    }
}
