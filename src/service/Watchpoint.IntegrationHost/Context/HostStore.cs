using System.Security.Cryptography;
using Google.Protobuf;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>
/// The connection store, held by the node (authoritative, replicated): every call is a context request (IHO §5.3). On a remote host
/// (<see cref="HostSession.Buffer"/>) a write that no node can take is kept next to the buffered observations (IHO §10): the connector
/// goes on, and the node gets the last value of each key once it has confirmed every observation reported before it, and only if nobody
/// else changed the entry meanwhile. So a cursor is never ahead of its events on the node, and the next instance does not read again
/// from the source what the buffer still sends.
/// </summary>
#pragma warning disable CA1001 // The gate has no wait handle to free, and a write can end after the instance.
internal sealed class HostStore(string instance, string connection, HostSession session) : IConnectionStore
#pragma warning restore CA1001
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    // By key: what the node can have now, as far as this instance knows (more than one when an answer is missing).
    private readonly Dictionary<string, List<byte[]>> _known = new(StringComparer.Ordinal);

    public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct)
    {
        if (session.Buffer is not { } buffer)
        {
            return await ReadAsync(key, ct).ConfigureAwait(false);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var kept = buffer.StoreWrite(connection, key);
            if (session.IsLinkUp)
            {
                try
                {
                    using var link = CancellationTokenSource.CreateLinkedTokenSource(ct, session.LinkDown);
                    var value = await ReadAsync(key, link.Token).ConfigureAwait(false);
                    var hash = StoreWrite.Hash(value);
                    if (kept is not null && kept.Knows(hash))
                    {
                        return kept.Value;
                    }

                    // Changed elsewhere: that counts.
                    buffer.DeleteStoreWrite(connection, key);
                    _known[key] = [hash];
                    return value;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && session.LinkDown.IsCancellationRequested)
                {
                    // The node went away: below.
                }
            }

            if (kept is not null)
            {
                return kept.Value;
            }
        }
        finally
        {
            _gate.Release();
        }

        // Nothing is known here: only a node can tell.
        return await ReadAsync(key, ct).ConfigureAwait(false);
    }

    public ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) => WriteAsync(key, value.ToArray(), ct);

    public ValueTask DeleteAsync(string key, CancellationToken ct) => WriteAsync(key, null, ct);

    /// <summary>Gives the node the writes kept for this connection whose observations it has confirmed.</summary>
    public async Task PushAsync()
    {
        if (session.Buffer is not { HasStoreWrites: true } buffer)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var down = session.LinkDown;
            foreach (var kept in buffer.ConfirmedStoreWrites(connection))
            {
                if (down.IsCancellationRequested || session.ConnectionOf(instance) is null)
                {
                    return;
                }

                // The answer can be lost: from here on the node can have it.
                var hash = StoreWrite.Hash(kept.Value);
                buffer.KnowStoreValue(connection, kept.Key, hash);
                var replace = new StoreReplace { Key = kept.Key, Known = { kept.Known.Select(k => ByteString.CopyFrom(k)) } };
                if (kept.Value is not null)
                {
                    replace.Value = ByteString.CopyFrom(kept.Value);
                }

                var reply = await session.CallContextAsync(new ContextRequest { InstanceId = instance, StoreReplace = replace }, down).ConfigureAwait(false);
                switch (reply.Error?.Code)
                {
                    case null or "":
                        buffer.DeleteStoreWrite(connection, kept.Key);
                        _known[kept.Key] = [hash];
                        break;

                    // Changed elsewhere, over a limit, or a node that does not know the request: it will never be taken.
                    case "iho.store.changed" or "irt.store.limit" or "iho.context.unknown":
                        buffer.DeleteStoreWrite(connection, kept.Key);
                        _known.Remove(kept.Key);
                        session.StoreWriteDropped(connection, kept.Key, reply.Error.Code);
                        break;

                    default:
                        // The instance is over there, or the database is away: kept for the next time.
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The node went away: kept.
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask WriteAsync(string key, byte[]? value, CancellationToken ct)
    {
        if (session.Buffer is not { } buffer)
        {
            await SendAsync(key, value, ct).ConfigureAwait(false);
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var kept = buffer.StoreWrite(connection, key);
            if (kept is null && session.IsLinkUp)
            {
                try
                {
                    using var link = CancellationTokenSource.CreateLinkedTokenSource(ct, session.LinkDown);
                    await SendAsync(key, value, link.Token).ConfigureAwait(false);
                    _known[key] = [StoreWrite.Hash(value)];
                    return;
                }
                catch (OperationCanceledException)
                {
                    // The node may have it, or not.
                    if (_known.TryGetValue(key, out var known))
                    {
                        known.Add(StoreWrite.Hash(value));
                    }

                    if (ct.IsCancellationRequested || !session.LinkDown.IsCancellationRequested)
                    {
                        throw;
                    }
                }
            }

            if (session.ConnectionOf(instance) is null)
            {
                throw new OperationCanceledException("The connector instance is stopped.");
            }

            if ((kept?.Known ?? _known.GetValueOrDefault(key)) is { } before && buffer.TryKeepStoreWrite(connection, new StoreWrite(key, value, before)))
            {
                if (session.IsLinkUp)
                {
                    _ = PushAsync();
                }

                return;
            }
        }
        finally
        {
            _gate.Release();
        }

        // A value that was never read, or too much to keep: it waits for a node.
        await SendAsync(key, value, ct).ConfigureAwait(false);
    }

    private async Task<byte[]?> ReadAsync(string key, CancellationToken ct)
    {
        var reply = await CallAsync(new ContextRequest { StoreGet = key }, ct).ConfigureAwait(false);
        return reply.Value is { HasValue: true } value ? value.Value.ToByteArray() : null;
    }

    private Task<ContextReply> SendAsync(string key, byte[]? value, CancellationToken ct) =>
        CallAsync(value is null ? new ContextRequest { StoreDelete = key } : new ContextRequest { StoreSet = new StoreSet { Key = key, Value = ByteString.CopyFrom(value) } }, ct);

    private async Task<ContextReply> CallAsync(ContextRequest request, CancellationToken ct)
    {
        request.InstanceId = instance;
        var reply = await session.CallContextAsync(request, ct).ConfigureAwait(false);
        return reply.Error is { } error ? throw new InvalidOperationException(error.Code + ": " + string.Join(", ", error.Args?.Entries.Select(a => $"{a.Key}={a.Value}") ?? [])) : reply;
    }
}

/// <summary>A write to the connection store that no node has taken yet.</summary>
/// <param name="Key">The key.</param>
/// <param name="Value">The value, or <see langword="null"/>: the entry is deleted.</param>
/// <param name="Known">What the node can have now (<see cref="Hash"/>): it is replaced only then.</param>
internal sealed record StoreWrite(string Key, byte[]? Value, IReadOnlyList<byte[]> Known)
{
    /// <summary>The SHA-256 of a value; empty for no entry.</summary>
    public static byte[] Hash(byte[]? value) => value is null ? [] : SHA256.HashData(value);

    public bool Knows(byte[] hash) => Known.Any(k => k.AsSpan().SequenceEqual(hash));
}
