using Watchpoint.Audit.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Failover;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Cluster.Internal.Placement;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Time;

namespace Watchpoint.Cluster.Tests.Support;

/// <summary>The shared cluster stores of a test: the <c>wp_members</c> and <c>wp_leases</c> buckets.</summary>
internal sealed class TestCluster
{
    public InMemoryKv Members { get; } = new();

    public InMemoryKv Leases { get; } = new();

    public InMemoryKv Placement { get; } = new();

    public Guid SiteId { get; } = Guid.CreateVersion7();

    public bool Unavailable
    {
        set
        {
            Members.Unavailable = value;
            Leases.Unavailable = value;
        }
    }
}

/// <summary>One node of a test cluster, wired like the cluster module, driven by hand (no background loops).</summary>
internal sealed class TestNode
{
    private readonly TestCluster _cluster;
    private readonly Dictionary<string, ulong> _seenMembers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ulong> _seenLeases = new(StringComparer.Ordinal);
    private readonly SwitchableKv _members;
    private readonly SwitchableKv _leases;
    private readonly SwitchableKv _placement;

    public TestNode(TestCluster cluster, TestClock clock, ClusterSettings? settings = null, IReadOnlySet<NodeRole>? roles = null,
        Func<string?>? joinBlocked = null, Guid? siteId = null, IPlacementSource? source = null, Func<NodeLoad>? load = null,
        Func<DateTimeOffset?>? standbyUntil = null)
    {
        _cluster = cluster;
        Clock = clock;
        Settings = settings ?? new ClusterSettings();
        Id = NodeId.New();
        var log = Logs.CreateLogger("cluster");
        Quorum = new QuorumMonitor(Settings, clock, log);
        _members = new SwitchableKv(cluster.Members);
        _leases = new SwitchableKv(cluster.Leases);
        Leases = new JetStreamLeaseManager(_leases, Id, Settings, clock, log);
        Leases.WriteSucceeded += Quorum.ReportSuccess;
        Leases.WriteFailed += Quorum.ReportFailure;
        Renewer = new LeaseRenewer(Leases, Settings, clock, log);
        Identity = new ClusterNodeIdentity(
            Id, "node-" + Id.Value.ToString("N")[..6], roles ?? Enum.GetValues<NodeRole>().ToHashSet(), "1.2.3",
            [new Uri($"https://node-{Id.Value.ToString("N")[^12..]}.example:8443"), new Uri($"nats://node-{Id.Value.ToString("N")[^12..]}.example:6222")], "linux", siteId ?? cluster.SiteId);
        Membership = new MembershipService(_members, Identity, Settings, Quorum, clock, log, joinBlocked, load, source is null ? null : () => source.LinkedHosts, standbyUntil);
        Failover = new FailoverMonitor(Leases, Membership, Settings, clock, log);
        _placement = new SwitchableKv(cluster.Placement);
        Orders = new PlacementOrders(_placement, Settings, clock);
        var placement = new LeasePlacement(PlacementEngine.Instance, source, Orders);
        Moves = new PlacementMoves(_placement, Settings, clock);
        Ownership = new OwnershipService(Renewer, Leases, Membership, Quorum, Settings, clock, log, placement, Failover, Moves, Orders);
        Control = new PlacementControl(Orders, Moves, placement, Ownership, Leases, Membership, new ListAudit(Audited), clock, log);
        Rebalancer = new Rebalancer(Moves, PlacementEngine.Instance, placement, Leases, Membership, Ownership, Settings, clock, log);
        Gate = new ClusterLeaseGate(Renewer, Leases, Membership, Ownership, Settings, clock);
    }

    public NodeId Id { get; }

    public LogCollector Logs { get; } = new();

    /// <summary>Sets whether this node alone is cut from the JetStream majority (its writes fail, it sees no changes).</summary>
    public bool Isolated
    {
        get => _leases.Unavailable;
        set
        {
            _members.Unavailable = value;
            _leases.Unavailable = value;
        }
    }

    /// <summary>
    /// Sets whether this node is cut from the JetStream majority together with the server that leads <c>wp_leases</c>: its
    /// heartbeats fail, but that server keeps answering conflicts to its lease writes (CLU-U-083, CLU-U-084).
    /// </summary>
    public bool IsolatedWithLeader
    {
        get => _leases.IsolatedLeader;
        set
        {
            _members.Unavailable = value;
            _leases.IsolatedLeader = value;
        }
    }

    /// <summary>Gets this node's view of <c>wp_leases</c>.</summary>
    public SwitchableKv LeaseStore => _leases;

    /// <summary>Gets or sets a value indicating whether membership writes hang instead of failing (an isolated server that does not answer).</summary>
    public bool HeartbeatsHang
    {
        get => _members.Hang;
        set => _members.Hang = value;
    }

    /// <summary>Gets or sets a value indicating whether the watches deliver nothing although writes work (watches not open yet).</summary>
    public bool WatchesStalled { get; set; }

    public FailoverMonitor Failover { get; }

    public TestClock Clock { get; }

    public ClusterSettings Settings { get; }

    public ClusterNodeIdentity Identity { get; }

    public QuorumMonitor Quorum { get; }

    public JetStreamLeaseManager Leases { get; }

    public LeaseRenewer Renewer { get; }

    public MembershipService Membership { get; }

    public OwnershipService Ownership { get; }

    public PlacementMoves Moves { get; }

    public PlacementOrders Orders { get; }

    public PlacementControl Control { get; }

    /// <summary>Gets what <see cref="Control"/> audited.</summary>
    public List<AuditRecord> Audited { get; } = [];

    public Rebalancer Rebalancer { get; }

    public ClusterLeaseGate Gate { get; }

    /// <summary>Applies the watched changes of both buckets made since the last sync.</summary>
    public void Sync()
    {
        if (Isolated || IsolatedWithLeader || WatchesStalled)
        {
            return;
        }

        foreach (var entry in _cluster.Members.Entries.Values.OrderBy(e => e.Revision))
        {
            if (!_seenMembers.TryGetValue(entry.Key, out var seen) || seen < entry.Revision)
            {
                _seenMembers[entry.Key] = entry.Revision;
                Membership.Apply(entry);
            }
        }

        foreach (var entry in _cluster.Placement.Entries.Values)
        {
            Moves.Apply(entry);
        }

        Orders.Read(_cluster.Placement.Entries.GetValueOrDefault("orders"));

        foreach (var entry in _cluster.Leases.Entries.Values.OrderBy(e => e.Revision))
        {
            if (!_seenLeases.TryGetValue(entry.Key, out var seen) || seen < entry.Revision)
            {
                _seenLeases[entry.Key] = entry.Revision;
                var key = new LeaseKey(entry.Key);
                Leases.Apply(new LeaseChange(key, entry.Deleted ? null : JetStreamLeaseManager.Decode(key, entry)) { Revision = entry.Revision });
            }
        }
    }

    /// <summary>One round of the background loops: heartbeat, sync, reachability, quorum, renewal, reconcile.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        await Membership.HeartbeatAsync(ct);
        Sync();
        Membership.CheckReachability();
        Quorum.Check();
        await Renewer.RenewAllAsync(ct);
        await Ownership.ReconcileAsync(ct);
        await Ownership.HandOverDueAsync(ct);
        Sync();
    }
}

/// <summary>Helpers to run several nodes on one clock.</summary>
internal static class TestNodes
{
    /// <summary>Advances the shared clock by <paramref name="step"/> and ticks every node, <paramref name="rounds"/> times.</summary>
    public static async Task RunAsync(TestClock clock, IReadOnlyList<TestNode> nodes, int rounds, TimeSpan step, CancellationToken ct)
    {
        for (var i = 0; i < rounds; i++)
        {
            clock.Advance(step);
            foreach (var node in nodes)
            {
                await node.TickAsync(ct);
            }
        }
    }
}
