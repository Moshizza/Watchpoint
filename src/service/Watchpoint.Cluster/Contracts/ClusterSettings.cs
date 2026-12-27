using Microsoft.Extensions.Configuration;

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

    /// <summary>Gets the time a node waits after it joined and read the members before acquiring leases, so that the nodes starting with it appear.</summary>
    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Gets the time a free lease waits for its preferred node before another node takes it.</summary>
    public TimeSpan TakeoverGrace { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Gets when work that is held moves to another node (spec CLU §9).</summary>
    public RebalanceSettings Rebalance { get; init; } = new();

    /// <summary>Gets the most bytes of files that are on the way between the nodes at once (spec CLU §10), when the bucket is made.</summary>
    public long FileTransportBytes { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Gets the local deadline of a lease: last successful renewal + TTL − clock skew (spec CLU §5).</summary>
    public TimeSpan LocalValidity => LeaseTtl - MaxClockSkew;

    /// <summary>Reads the <c>Cluster</c> section and checks the timings (spec CLU §5, ADR-001).</summary>
    /// <param name="configuration">The configuration root.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="InvalidOperationException">A setting is out of range.</exception>
    public static ClusterSettings Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var settings = configuration.GetSection(SectionName).Get<ClusterSettings>() ?? new ClusterSettings();
        settings.Validate();
        return settings;
    }

    /// <summary>Checks the timings: a lease outlives several renewals and the clock skew allowance.</summary>
    /// <exception cref="InvalidOperationException">A setting is out of range.</exception>
    public void Validate()
    {
        static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        Require(RenewInterval > TimeSpan.Zero && HeartbeatInterval > TimeSpan.Zero, "Cluster:RenewInterval and Cluster:HeartbeatInterval must be positive.");
        Require(MaxClockSkew >= TimeSpan.Zero, "Cluster:MaxClockSkew must not be negative.");
        Require(LeaseTtl >= (RenewInterval * 3) + MaxClockSkew, "Cluster:LeaseTtl must be at least 3 × RenewInterval + MaxClockSkew.");
        Require(QuorumLossTimeout > RenewInterval && QuorumLossTimeout < LocalValidity,
            "Cluster:QuorumLossTimeout must be longer than RenewInterval and shorter than LeaseTtl − MaxClockSkew.");
        Require(UnreachableAfter > HeartbeatInterval, "Cluster:UnreachableAfter must be longer than HeartbeatInterval.");
        Require(Replicas is 1 or 3 or 5, "Cluster:Replicas must be 1, 3 or 5.");
        Require(FileTransportBytes >= Internal.Files.ObjectStoreTransport.SmallestBucket, "Cluster:FileTransportBytes must be 268435456 (256 MB) or more.");
        Require(RenewalConcurrency > 0, "Cluster:RenewalConcurrency must be positive.");
        Require(SettleDelay >= TimeSpan.Zero && TakeoverGrace >= TimeSpan.Zero, "Cluster:SettleDelay and Cluster:TakeoverGrace must not be negative.");
        Require(Rebalance.Interval > TimeSpan.Zero && Rebalance.Rest >= TimeSpan.Zero, "Cluster:Rebalance:Interval must be positive and Cluster:Rebalance:Rest not negative.");
        Require(Rebalance.Threshold > 0 && Rebalance.MaxMovesPerMinute > 0 && Rebalance.MaxBacklog >= 0,
            "Cluster:Rebalance:Threshold and MaxMovesPerMinute must be positive and MaxBacklog not negative.");
        Require(!string.IsNullOrWhiteSpace(BucketPrefix), "Cluster:BucketPrefix must not be empty.");
    }
}

/// <summary>The settings <c>Cluster:Rebalance</c> (spec CLU §9, §12).</summary>
public sealed record RebalanceSettings
{
    /// <summary>Gets a value indicating whether work moves by itself (on).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Gets how often the loads are compared when no node joined, left or changed (5 min).</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets how far above the mean load a node may be (0.25).</summary>
    public double Threshold { get; init; } = 0.25;

    /// <summary>Gets the most moves in a minute (2).</summary>
    public int MaxMovesPerMinute { get; init; } = 2;

    /// <summary>Gets how long work that moved stays where it is (10 min).</summary>
    public TimeSpan Rest { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets the observations waiting on a node above which nothing moves (5,000).</summary>
    public long MaxBacklog { get; init; } = 5_000;
}
