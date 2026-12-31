using System.Runtime.CompilerServices;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Cluster.Internal.Kv;

/// <summary>A cluster KV bucket in JetStream (spec CLU §4–§5: <c>wp_leases</c> and <c>wp_members</c>, R3, history 1).</summary>
internal sealed class JetStreamClusterKv : IClusterKv
{
    private static readonly NatsRawSerializer<ReadOnlyMemory<byte>> _serializer = NatsRawSerializer<ReadOnlyMemory<byte>>.Default;

    /// <summary>JetStream error "stream name already in use with a different configuration".</summary>
    private const int OtherConfiguration = 10058;

    private readonly INatsKVStore _store;

    private JetStreamClusterKv(INatsKVStore store) => _store = store;

    public string Bucket => _store.Bucket;

    /// <summary>Opens the bucket, creating it (or updating its replicas) when needed.</summary>
    /// <param name="connection">The NATS connection.</param>
    /// <param name="bucket">The bucket name.</param>
    /// <param name="replicas">The replicas (3 in a cluster).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="servers">The servers of a cluster that grows by itself (CLU §4.4), which the replicas follow up to <paramref name="replicas"/>.</param>
    /// <returns>The bucket.</returns>
    /// <exception cref="KvUnavailableException">JetStream did not answer.</exception>
    public static async Task<JetStreamClusterKv> OpenAsync(INatsConnection connection, string bucket, int replicas, CancellationToken ct, IEventLogServers? servers = null)
    {
        try
        {
            var context = new NatsKVContext(new NatsJSContext((NatsConnection)connection));
            var config = new NatsKVConfig(bucket) { History = 1, NumberOfReplicas = replicas, Storage = NatsKVStorageType.File };
            var count = servers is null ? (int?)null : await servers.CountAsync(ct).ConfigureAwait(false);
            return new JetStreamClusterKv(await CreateOrUpdateAsync(context, config, count, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException)
        {
            throw new KvUnavailableException($"KV bucket {bucket} could not be opened: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Creates first, and updates only a bucket that exists with another configuration. The client's own create-or-update sends
    /// the update first: when two nodes start together, an update that meets the other node's create of the same bucket leaves
    /// both requests without an answer, and each node waits 5 s per bucket (measured on nats-server 2.15.2, T9.02e). A create
    /// with the configuration of the existing bucket is answered like the first one. The name is in use from the moment another
    /// node asks for it, before the bucket can be read (#938): then it is not updated, and the caller's next try finds it.
    /// </summary>
    private static async Task<INatsKVStore> CreateOrUpdateAsync(NatsKVContext context, NatsKVConfig config, int? servers, CancellationToken ct)
    {
        try
        {
            return await context.CreateStoreAsync(servers is { } now ? config with { NumberOfReplicas = EventLogCopies.For(config.NumberOfReplicas, now, 0) } : config, ct)
                .ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.ErrCode == OtherConfiguration)
        {
            var existing = (await context.JetStreamContext.GetStreamAsync("KV_" + config.Bucket, cancellationToken: ct).ConfigureAwait(false)).Info.Config.NumReplicas;
            if (servers is { } now)
            {
                config = config with { NumberOfReplicas = EventLogCopies.For(config.NumberOfReplicas, now, existing) };
            }

            return await context.UpdateStoreAsync(config, ct).ConfigureAwait(false);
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
