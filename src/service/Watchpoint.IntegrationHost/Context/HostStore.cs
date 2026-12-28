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
internal sealed class HostStore : IConnectionStore
{
    private readonly string _instance;
    private readonly string _connection;
    private readonly HostSession _session;
    private readonly ConnectionWrites _writes;

    /// <summary>From here on this instance writes for the connection, and none before it.</summary>
    public HostStore(string instance, string connection, HostSession session)
    {
        _instance = instance;
        _connection = connection;
        _session = session;
        _writes = session.WritesOf(connection);
        _writes.Owner = this;
    }

    private bool IsOver => _writes.Owner != this || _session.ConnectionOf(_instance) is null;

    public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct)
    {
        if (_session.Buffer is not { } buffer)
        {
            return await ReadAsync(key, ct).ConfigureAwait(false);
        }

        await _writes.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var kept = IsOver ? null : buffer.StoreWrite(_connection, key);
            if (!IsOver && _session.IsLinkUp)
            {
                try
                {
                    using var link = CancellationTokenSource.CreateLinkedTokenSource(ct, _session.LinkDown);
                    var value = await ReadAsync(key, link.Token).ConfigureAwait(false);
                    var hash = StoreWrite.Hash(value);
                    if (kept is not null && kept.Knows(hash))
                    {
                        return kept.Value;
                    }

                    // Changed elsewhere: that counts.
                    buffer.DeleteStoreWrite(_connection, key);
                    _writes.Known[key] = [hash];
                    return value;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && _session.LinkDown.IsCancellationRequested)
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
            _writes.Gate.Release();
        }

        // Nothing is known here: only a node can tell.
        return await ReadAsync(key, ct).ConfigureAwait(false);
    }

    public ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) => WriteAsync(key, value.ToArray(), ct);

    public ValueTask DeleteAsync(string key, CancellationToken ct) => WriteAsync(key, null, ct);

    /// <summary>Gives the node the writes kept for this connection whose observations it has confirmed.</summary>
    public async Task PushAsync()
    {
        if (_session.Buffer is not { HasStoreWrites: true } buffer)
        {
            return;
        }

        await _writes.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var down = _session.LinkDown;
            while (buffer.ConfirmedStoreWrites(_connection) is [var kept, ..])
            {
                if (down.IsCancellationRequested || IsOver)
                {
                    return;
                }

                // The answer can be lost: from here on the node can have it.
                var hash = StoreWrite.Hash(kept.Value);
                buffer.KnowStoreValue(_connection, kept.Key, hash);
                var replace = new StoreReplace { Key = kept.Key, Known = { kept.Known.Select(k => ByteString.CopyFrom(k)) } };
                if (kept.Value is not null)
                {
                    replace.Value = ByteString.CopyFrom(kept.Value);
                }

                var reply = await _session.CallContextAsync(new ContextRequest { InstanceId = _instance, StoreReplace = replace }, down).ConfigureAwait(false);
                switch (reply.Error?.Code)
                {
                    case null or "":
                        buffer.StoreWriteTaken(_connection, kept.Key, hash);
                        _writes.Known[kept.Key] = [hash];
                        break;

                    // Changed elsewhere, over a limit, or a node that does not know the request: it will never be taken.
                    case "iho.store.changed" or "irt.store.limit" or "iho.context.unknown":
                        buffer.DeleteStoreWrite(_connection, kept.Key);
                        _writes.Known.Remove(kept.Key);
                        _session.StoreWriteDropped(_connection, kept.Key, reply.Error.Code);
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
            _writes.Gate.Release();
        }
    }

    private async ValueTask WriteAsync(string key, byte[]? value, CancellationToken ct)
    {
        if (_session.Buffer is not { } buffer)
        {
            await SendAsync(key, value, ct).ConfigureAwait(false);
            return;
        }

        await _writes.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsOver)
            {
                // The next instance may write already: an older value must not come after its own.
                _session.RefusedAsOver(_instance, "the store write of " + key);
                throw new OperationCanceledException("The connector instance is stopped.");
            }

            var kept = buffer.StoreWrite(_connection, key);
            if (kept is null && _session.IsLinkUp)
            {
                try
                {
                    using var link = CancellationTokenSource.CreateLinkedTokenSource(ct, _session.LinkDown);
                    await SendAsync(key, value, link.Token).ConfigureAwait(false);
                    _writes.Known[key] = [StoreWrite.Hash(value)];
                    return;
                }
                catch (OperationCanceledException)
                {
                    // The node may have it, or not.
                    if (_writes.Known.TryGetValue(key, out var known))
                    {
                        known.Add(StoreWrite.Hash(value));
                    }

                    if (ct.IsCancellationRequested || !_session.LinkDown.IsCancellationRequested)
                    {
                        throw;
                    }
                }
            }

            if (IsOver)
            {
                _session.RefusedAsOver(_instance, "the store write of " + key);
                throw new OperationCanceledException("The connector instance is stopped.");
            }

            if ((kept?.Known ?? _writes.Known.GetValueOrDefault(key)) is { } before && buffer.TryKeepStoreWrite(_connection, new StoreWrite(key, value, before)))
            {
                if (_session.IsLinkUp)
                {
                    _ = PushAsync();
                }

                return;
            }
        }
        finally
        {
            _writes.Gate.Release();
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
        request.InstanceId = _instance;
        var reply = await _session.CallContextAsync(request, ct).ConfigureAwait(false);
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

/// <summary>What the instances of a connection share, one after the other: its writes go one at a time, and only the newest instance makes any.</summary>
#pragma warning disable CA1001 // The gate has no wait handle to free, and a write can end after the instance.
internal sealed class ConnectionWrites
#pragma warning restore CA1001
{
    private volatile HostStore? _owner;

    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>Gets or sets the store of the newest instance.</summary>
    public HostStore? Owner
    {
        get => _owner;
        set => _owner = value;
    }

    /// <summary>Gets, by key, what the node can have now (more than one when an answer is missing); used under the gate.</summary>
    public Dictionary<string, List<byte[]>> Known { get; } = new(StringComparer.Ordinal);
}
