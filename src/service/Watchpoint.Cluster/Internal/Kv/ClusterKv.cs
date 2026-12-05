namespace Watchpoint.Cluster.Internal.Kv;

/// <summary>An entry of a cluster KV bucket.</summary>
/// <param name="Key">The key.</param>
/// <param name="Value">The value; empty for a deleted entry.</param>
/// <param name="Revision">The revision (bucket stream sequence), strictly increasing across the bucket.</param>
/// <param name="Deleted">Whether the entry is a delete marker.</param>
internal sealed record KvEntry(string Key, ReadOnlyMemory<byte> Value, ulong Revision, bool Deleted);

/// <summary>
/// The operations of a JetStream KV bucket the cluster needs (spec CLU §4–§5): compare-and-set on revisions and watches.
/// JetStream in production (<see cref="JetStreamClusterKv"/>); unit tests may use an in-memory store.
/// </summary>
internal interface IClusterKv
{
    /// <summary>Gets the bucket name.</summary>
    string Bucket { get; }

    /// <summary>Returns the entry of a key.</summary>
    /// <exception cref="KvUnavailableException">The store did not answer.</exception>
    ValueTask<KvEntry?> GetAsync(string key, CancellationToken ct);

    /// <summary>Creates a key that is absent or deleted; returns the new revision.</summary>
    /// <exception cref="KvConflictException">The key exists.</exception>
    /// <exception cref="KvUnavailableException">The store did not answer: the write may or may not be stored.</exception>
    ValueTask<ulong> CreateAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct);

    /// <summary>Updates a key whose revision is <paramref name="expectedRevision"/>; returns the new revision.</summary>
    /// <exception cref="KvConflictException">The revision changed.</exception>
    /// <exception cref="KvUnavailableException">The store did not answer: the write may or may not be stored.</exception>
    ValueTask<ulong> UpdateAsync(string key, ReadOnlyMemory<byte> value, ulong expectedRevision, CancellationToken ct);

    /// <summary>Deletes a key whose revision is <paramref name="expectedRevision"/>.</summary>
    /// <exception cref="KvConflictException">The revision changed.</exception>
    /// <exception cref="KvUnavailableException">The store did not answer.</exception>
    ValueTask DeleteAsync(string key, ulong expectedRevision, CancellationToken ct);

    /// <summary>Writes a key whatever its revision; returns the new revision.</summary>
    /// <exception cref="KvUnavailableException">The store did not answer.</exception>
    ValueTask<ulong> PutAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct);

    /// <summary>Watches the keys matching <paramref name="filter"/> (NATS subject syntax, e.g. <c>partition.&gt;</c>): the current entries, then every change.</summary>
    /// <exception cref="KvUnavailableException">The watch broke off; watch again.</exception>
    IAsyncEnumerable<KvEntry> WatchAsync(string filter, CancellationToken ct);
}

/// <summary>A compare-and-set failed: the key exists or its revision changed.</summary>
internal sealed class KvConflictException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>The store did not answer (no JetStream majority, connection lost, timeout).</summary>
internal sealed class KvUnavailableException(string message, Exception? innerException = null) : Exception(message, innerException);
