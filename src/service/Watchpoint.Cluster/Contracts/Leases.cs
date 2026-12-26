using System.Globalization;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Contracts;

/// <summary>The name of a lease (spec CLU §5): <c>partition.17</c>, <c>connection.&lt;id&gt;</c>, <c>singleton.scheduler</c>.</summary>
/// <param name="Value">The key, a valid JetStream KV key (letters, digits, <c>-</c>, <c>_</c>, <c>.</c>).</param>
public readonly record struct LeaseKey(string Value)
{
    /// <summary>The prefix of partition leases.</summary>
    public const string PartitionPrefix = "partition.";

    /// <summary>The prefix of connection leases.</summary>
    public const string ConnectionPrefix = "connection.";

    /// <summary>The prefix of singleton leases.</summary>
    public const string SingletonPrefix = "singleton.";

    /// <summary>The lease of a pipeline partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The key.</returns>
    public static LeaseKey Partition(int partition) => new(PartitionPrefix + partition.ToString(CultureInfo.InvariantCulture));

    /// <summary>The lease of a connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The key.</returns>
    public static LeaseKey Connection(ConnectionId connection) => new(ConnectionPrefix + connection.Value.ToString("D"));

    /// <summary>The lease of a cluster-wide singleton, e.g. <c>scheduler</c> or <c>registry-outbox</c>.</summary>
    /// <param name="name">The singleton name.</param>
    /// <returns>The key.</returns>
    /// <exception cref="ArgumentException">The name is not a valid key part.</exception>
    public static LeaseKey Singleton(string name)
    {
        var key = new LeaseKey(SingletonPrefix + name);
        return key.IsValid ? key : throw new ArgumentException($"'{name}' is not a valid singleton name.", nameof(name));
    }

    /// <summary>Gets a value indicating whether the key can be stored: 1–256 characters of letters, digits, '-', '_', '.', not starting or ending with '.'.</summary>
    public bool IsValid =>
        !string.IsNullOrEmpty(Value) && Value.Length <= 256 && Value[0] != '.' && Value[^1] != '.' && !Value.Contains("..", StringComparison.Ordinal)
        && Value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>Returns the partition of a partition lease.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns><see langword="true"/> for a partition lease.</returns>
    public bool TryGetPartition(out int partition)
    {
        partition = -1;
        return Value is not null && Value.StartsWith(PartitionPrefix, StringComparison.Ordinal)
            && int.TryParse(Value.AsSpan(PartitionPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out partition);
    }

    /// <summary>Returns the connection of a connection lease.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns><see langword="true"/> for a connection lease.</returns>
    public bool TryGetConnection(out ConnectionId connection)
    {
        connection = default;
        if (Value is null || !Value.StartsWith(ConnectionPrefix, StringComparison.Ordinal) || !Guid.TryParseExact(Value.AsSpan(ConnectionPrefix.Length), "D", out var id) || id == Guid.Empty)
        {
            return false;
        }

        connection = ConnectionId.From(id);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Value;
}

/// <summary>
/// A fencing token (spec CLU §5): the KV revision of the lease acquisition, strictly increasing per key across the cluster. Work
/// carries it so that a stale owner is rejected.
/// </summary>
/// <param name="Value">The revision.</param>
public readonly record struct FencingToken(ulong Value) : IComparable<FencingToken>
{
    /// <inheritdoc />
    public int CompareTo(FencingToken other) => Value.CompareTo(other.Value);

    /// <summary>Compares two tokens.</summary>
    /// <param name="left">The left token.</param>
    /// <param name="right">The right token.</param>
    /// <returns>Whether <paramref name="left"/> is older.</returns>
    public static bool operator <(FencingToken left, FencingToken right) => left.Value < right.Value;

    /// <summary>Compares two tokens.</summary>
    /// <param name="left">The left token.</param>
    /// <param name="right">The right token.</param>
    /// <returns>Whether <paramref name="left"/> is newer.</returns>
    public static bool operator >(FencingToken left, FencingToken right) => left.Value > right.Value;

    /// <summary>Compares two tokens.</summary>
    /// <param name="left">The left token.</param>
    /// <param name="right">The right token.</param>
    /// <returns>Whether <paramref name="left"/> is older or equal.</returns>
    public static bool operator <=(FencingToken left, FencingToken right) => left.Value <= right.Value;

    /// <summary>Compares two tokens.</summary>
    /// <param name="left">The left token.</param>
    /// <param name="right">The right token.</param>
    /// <returns>Whether <paramref name="left"/> is newer or equal.</returns>
    public static bool operator >=(FencingToken left, FencingToken right) => left.Value >= right.Value;

    /// <inheritdoc />
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A lease as stored in <c>wp_leases</c> (spec CLU §5).</summary>
/// <param name="Key">The key.</param>
/// <param name="Owner">The owning node.</param>
/// <param name="Token">The fencing token (revision of the acquisition).</param>
/// <param name="ExpiresAt">When the lease expires unless renewed (owner's clock).</param>
public sealed record Lease(LeaseKey Key, NodeId Owner, FencingToken Token, DateTimeOffset ExpiresAt)
{
    /// <summary>Gets the current KV revision of the entry: the expected revision of the next renewal or release.</summary>
    public ulong Revision { get; init; }

    /// <summary>Gets when the lease was acquired.</summary>
    public DateTimeOffset AcquiredAt { get; init; }

    /// <summary>Gets the time to live each renewal extends the lease by.</summary>
    public TimeSpan Ttl { get; init; }
}

/// <summary>A change of a lease seen by a watch.</summary>
/// <param name="Key">The key.</param>
/// <param name="Current">The lease after the change; <see langword="null"/> when it was released.</param>
public sealed record LeaseChange(LeaseKey Key, Lease? Current)
{
    /// <summary>Gets the revision of the change.</summary>
    public ulong Revision { get; init; }
}

/// <summary>Leases with fencing tokens in JetStream KV (spec CLU §5). Store failures are returned as errors, never thrown.</summary>
public interface ILeaseManager
{
    /// <summary>Acquires a lease: creates it when absent, or takes it over when it expired more than the clock skew allowance ago.</summary>
    /// <param name="key">The key.</param>
    /// <param name="ttl">The time to live.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The lease, <c>cluster.lease.held</c> when another node holds it, or <c>cluster.no_quorum</c>.</returns>
    ValueTask<Result<Lease>> TryAcquireAsync(LeaseKey key, TimeSpan ttl, CancellationToken ct);

    /// <summary>Renews a lease with a compare-and-set on its revision.</summary>
    /// <param name="lease">The lease held.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The renewed lease (same token), <c>cluster.lease.lost</c> when another node took it, or <c>cluster.no_quorum</c>.</returns>
    ValueTask<Result<Lease>> RenewAsync(Lease lease, CancellationToken ct);

    /// <summary>Releases a lease (compare-and-set delete); a lease already taken by another node is left alone.</summary>
    /// <param name="lease">The lease held.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the release was attempted.</returns>
    ValueTask ReleaseAsync(Lease lease, CancellationToken ct);

    /// <summary>Returns the lease from the watched cache.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The lease, or <see langword="null"/> when none is held or the cache does not know it.</returns>
    Lease? Find(LeaseKey key);

    /// <summary>Returns the leases of the watched cache whose key starts with <paramref name="prefix"/>, ordered by key.</summary>
    /// <param name="prefix">The key prefix, e.g. <c>partition.</c>; empty for all.</param>
    /// <returns>The leases.</returns>
    IReadOnlyList<Lease> List(string prefix);

    /// <summary>Watches the leases whose key starts with <paramref name="prefix"/>: the current ones first, then every change.</summary>
    /// <param name="prefix">The key prefix, e.g. <c>partition.</c>; empty for all.</param>
    /// <param name="ct">The cancellation token that ends the watch.</param>
    /// <returns>The changes.</returns>
    IAsyncEnumerable<LeaseChange> WatchAsync(string prefix, CancellationToken ct);
}

/// <summary>A change of what this node owns.</summary>
/// <param name="Key">The lease.</param>
/// <param name="Gained">Whether the lease was gained (otherwise lost or released).</param>
/// <param name="Token">The fencing token of a gained lease.</param>
public sealed record OwnershipChange(LeaseKey Key, bool Gained, FencingToken? Token);

/// <summary>What this node owns (spec CLU §6). A single node without the cluster module owns everything.</summary>
public interface IOwnership
{
    /// <summary>Gets the partitions owned.</summary>
    IReadOnlySet<int> OwnedPartitions { get; }

    /// <summary>Returns whether this node runs a connection.</summary>
    /// <param name="id">The connection.</param>
    /// <returns><see langword="true"/> when owned.</returns>
    bool OwnsConnection(ConnectionId id);

    /// <summary>Returns whether this node runs a singleton.</summary>
    /// <param name="singleton">The singleton name.</param>
    /// <returns><see langword="true"/> when owned.</returns>
    bool IsSingletonOwner(string singleton);

    /// <summary>Returns the fencing token of an owned lease.</summary>
    /// <param name="key">The lease.</param>
    /// <returns>The token, or <see langword="null"/> when not owned.</returns>
    FencingToken? CurrentToken(LeaseKey key);

    /// <summary>Raised when a lease is gained or lost.</summary>
    event Action<OwnershipChange>? Changed;
}
