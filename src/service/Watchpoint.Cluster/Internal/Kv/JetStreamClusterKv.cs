using System.Runtime.CompilerServices;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;

namespace Watchpoint.Cluster.Internal.Kv;

/// <summary>A cluster KV bucket in JetStream (spec CLU §4–§5: <c>wp_leases</c> and <c>wp_members</c>, R3, history 1).</summary>
internal sealed class JetStreamClusterKv : IClusterKv
{
    private static readonly NatsRawSerializer<ReadOnlyMemory<byte>> _serializer = NatsRawSerializer<ReadOnlyMemory<byte>>.Default;
    private readonly INatsKVStore _store;

    private JetStreamClusterKv(INatsKVStore store) => _store = store;

    public string Bucket => _store.Bucket;

    /// <summary>Opens the bucket, creating it (or updating its replicas) when needed.</summary>
    /// <param name="connection">The NATS connection.</param>
    /// <param name="bucket">The bucket name.</param>
    /// <param name="replicas">The replicas (3 in a cluster).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The bucket.</returns>
    /// <exception cref="KvUnavailableException">JetStream did not answer.</exception>
    public static async Task<JetStreamClusterKv> OpenAsync(INatsConnection connection, string bucket, int replicas, CancellationToken ct)
    {
        try
        {
            var context = new NatsKVContext(new NatsJSContext((NatsConnection)connection));
            var store = await context.CreateOrUpdateStoreAsync(
                new NatsKVConfig(bucket) { History = 1, NumberOfReplicas = replicas, Storage = NatsKVStorageType.File },
                ct).ConfigureAwait(false);
            return new JetStreamClusterKv(store);
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException)
        {
            throw new KvUnavailableException($"KV bucket {bucket} could not be opened: {ex.Message}", ex);
        }
    }

    public async ValueTask<KvEntry?> GetAsync(string key, CancellationToken ct)
    {
        var result = await Call(() => _store.TryGetEntryAsync(key, serializer: _serializer, cancellationToken: ct)).ConfigureAwait(false);
        if (result.Success)
        {
            return ToEntry(result.Value);
        }

        return result.Error switch
        {
            NatsKVKeyDeletedException deleted => new KvEntry(key, ReadOnlyMemory<byte>.Empty, deleted.Revision, Deleted: true),
            NatsKVKeyNotFoundException => null,
            var ex => throw Unavailable(ex),
        };
    }

    public async ValueTask<ulong> CreateAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        var result = await Call(() => _store.TryCreateAsync(key, value, serializer: _serializer, cancellationToken: ct)).ConfigureAwait(false);
        return result.Success ? result.Value : throw Map(result.Error);
    }

    public async ValueTask<ulong> UpdateAsync(string key, ReadOnlyMemory<byte> value, ulong expectedRevision, CancellationToken ct)
    {
        var result = await Call(() => _store.TryUpdateAsync(key, value, expectedRevision, serializer: _serializer, cancellationToken: ct)).ConfigureAwait(false);
        return result.Success ? result.Value : throw Map(result.Error);
    }

    public async ValueTask DeleteAsync(string key, ulong expectedRevision, CancellationToken ct)
    {
        var result = await Call(() => _store.TryDeleteAsync(key, new NatsKVDeleteOpts { Revision = expectedRevision }, ct)).ConfigureAwait(false);
        if (!result.Success)
        {
            throw Map(result.Error);
        }
    }

    public async ValueTask<ulong> PutAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        var result = await Call(() => _store.TryPutAsync(key, value, serializer: _serializer, cancellationToken: ct)).ConfigureAwait(false);
        return result.Success ? result.Value : throw Map(result.Error);
    }

    public async IAsyncEnumerable<KvEntry> WatchAsync(string filter, [EnumeratorCancellation] CancellationToken ct)
    {
        var watch = _store.WatchAsync(filter, _serializer, new NatsKVWatchOpts { MetaOnly = false }, ct).GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                NatsKVEntry<ReadOnlyMemory<byte>> entry;
                try
                {
                    if (!await watch.MoveNextAsync().ConfigureAwait(false))
                    {
                        yield break;
                    }

                    entry = watch.Current;
                }
                catch (Exception ex) when (ex is NatsException or TimeoutException && !ct.IsCancellationRequested)
                {
                    throw Unavailable(ex);
                }

                yield return ToEntry(entry);
            }
        }
        finally
        {
            await watch.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static KvEntry ToEntry(NatsKVEntry<ReadOnlyMemory<byte>> entry) =>
        new(entry.Key, entry.Operation == NatsKVOperation.Put ? entry.Value : ReadOnlyMemory<byte>.Empty, entry.Revision, entry.Operation != NatsKVOperation.Put);

    private static async ValueTask<NatsResult<T>> Call<T>(Func<ValueTask<NatsResult<T>>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException)
        {
            throw Unavailable(ex);
        }
    }

    private static async ValueTask<NatsResult> Call(Func<ValueTask<NatsResult>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException)
        {
            throw Unavailable(ex);
        }
    }

    private static Exception Map(Exception error) => error switch
    {
        NatsKVCreateException or NatsKVWrongLastRevisionException => new KvConflictException(error.Message, error),
        OperationCanceledException => error,
        _ => Unavailable(error),
    };

    private static KvUnavailableException Unavailable(Exception error) => new(error.Message, error);
}
