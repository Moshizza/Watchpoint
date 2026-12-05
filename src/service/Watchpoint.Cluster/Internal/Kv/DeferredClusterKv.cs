using System.Runtime.CompilerServices;

namespace Watchpoint.Cluster.Internal.Kv;

/// <summary>
/// A bucket opened at start-up (<see cref="ClusterRuntime"/>): the services are built by dependency injection before NATS is
/// reachable, so every call answers <see cref="KvUnavailableException"/> until <see cref="Open"/>.
/// </summary>
/// <param name="bucket">The bucket name.</param>
internal sealed class DeferredClusterKv(string bucket) : IClusterKv
{
    private IClusterKv? _inner;

    public string Bucket { get; } = bucket;

    /// <summary>Gets a value indicating whether the bucket is open.</summary>
    public bool IsOpen => Volatile.Read(ref _inner) is not null;

    /// <summary>Sets the opened bucket.</summary>
    public void Open(IClusterKv inner) => Volatile.Write(ref _inner, inner);

    public ValueTask<KvEntry?> GetAsync(string key, CancellationToken ct) => Inner.GetAsync(key, ct);

    public ValueTask<ulong> CreateAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) => Inner.CreateAsync(key, value, ct);

    public ValueTask<ulong> UpdateAsync(string key, ReadOnlyMemory<byte> value, ulong expectedRevision, CancellationToken ct) =>
        Inner.UpdateAsync(key, value, expectedRevision, ct);

    public ValueTask DeleteAsync(string key, ulong expectedRevision, CancellationToken ct) => Inner.DeleteAsync(key, expectedRevision, ct);

    public ValueTask<ulong> PutAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) => Inner.PutAsync(key, value, ct);

    public async IAsyncEnumerable<KvEntry> WatchAsync(string filter, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var entry in Inner.WatchAsync(filter, ct).ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    private IClusterKv Inner => Volatile.Read(ref _inner) ?? throw new KvUnavailableException($"Bucket {Bucket} is not open yet.");
}
