namespace Watchpoint.Cluster.Contracts;

/// <summary>Settings of the cluster module (spec CLU §12, section <c>Cluster</c>).</summary>
public sealed record ClusterSettings
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Cluster";

    /// <summary>Gets a value indicating whether the cluster module runs; off = single node, owns everything.</summary>
    public bool Enabled { get; init; }

    /// <summary>Gets the lease time to live (ADR-001: 15 s).</summary>
    public TimeSpan LeaseTtl { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Gets the renewal interval (2 s).</summary>
    public TimeSpan RenewInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the time without a successful write after which the node isolates itself (10 s).</summary>
    public TimeSpan QuorumLossTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the clock skew allowance between nodes (2 s).</summary>
    public TimeSpan MaxClockSkew { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the heartbeat interval (2 s).</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the time without a heartbeat after which a member is shown unreachable (10 s).</summary>
    public TimeSpan UnreachableAfter { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the replicas of the cluster KV buckets (3 in a cluster, 1 on a single node in tests).</summary>
    public int Replicas { get; init; } = 3;

    /// <summary>Gets the prefix of the KV bucket names (tests isolate with a unique prefix).</summary>
    public string BucketPrefix { get; init; } = "wp_";

    /// <summary>Gets the CAS operations in flight during a renewal round (ADR-001: 256 for 5,000 leases in ~100 ms).</summary>
    public int RenewalConcurrency { get; init; } = 256;

    /// <summary>Gets the time a node waits after start before acquiring leases, so that the other members are known.</summary>
    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Gets the time a free lease waits for its preferred node before another node takes it.</summary>
    public TimeSpan TakeoverGrace { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Gets the local deadline of a lease: last successful renewal + TTL − clock skew (spec CLU §5).</summary>
    public TimeSpan LocalValidity => LeaseTtl - MaxClockSkew;
}
