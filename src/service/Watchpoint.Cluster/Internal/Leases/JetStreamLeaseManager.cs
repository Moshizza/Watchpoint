using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Internal.Leases;

/// <summary>
/// Leases with fencing tokens in the KV bucket <c>wp_leases</c> (spec CLU §5). Acquire is a compare-and-set create, or a
/// compare-and-set update of a lease that expired more than the clock skew allowance ago; the revision of that write
/// is the fencing token, kept in the value by every renewal. A renewal whose acknowledgement was lost but which was
/// stored is adopted: a conflict where the stored lease is still this node's with the same token is a success.
/// </summary>
internal sealed class JetStreamLeaseManager : ILeaseManager
{
    private readonly IClusterKv _kv;
    private readonly NodeId _self;
    private readonly ClusterSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, Lease> _cache = new(StringComparer.Ordinal);

    public JetStreamLeaseManager(IClusterKv kv, NodeId self, ClusterSettings settings, TimeProvider time, ILogger logger)
    {
        _kv = kv;
        _self = self;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    /// <summary>Raised after every successful write of this node (the quorum monitor's signal).</summary>
    public event Action? WriteSucceeded;

    /// <summary>Raised when a write failed because the store did not answer.</summary>
    public event Action? WriteFailed;

    public NodeId Self => _self;

    public async ValueTask<Result<Lease>> TryAcquireAsync(LeaseKey key, TimeSpan ttl, CancellationToken ct)
    {
        if (!key.IsValid)
        {
            throw new ArgumentException($"'{key.Value}' is not a valid lease key.", nameof(key));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        try
        {
            var current = await _kv.GetAsync(key.Value, ct).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            var value = new LeaseValue(_self.Value, now + ttl, now, Token: null, (long)ttl.TotalMilliseconds);
            ulong revision;
            if (current is null || current.Deleted)
            {
                revision = await _kv.CreateAsync(key.Value, Serialize(value), ct).ConfigureAwait(false);
            }
            else
            {
                var held = Decode(key, current);
                if (held is not null && held.Owner != _self && held.ExpiresAt >= now - _settings.MaxClockSkew)
                {
                    _cache[key.Value] = held;
                    return ClusterErrors.LeaseHeld(key, held.Owner);
                }

                // Expired (beyond the skew allowance), unreadable, or this node's own lease from before a restart:
                // taken over with a new token, so that work fenced with the old token is rejected.
                revision = await _kv.UpdateAsync(key.Value, Serialize(value), current.Revision, ct).ConfigureAwait(false);
            }

            var lease = new Lease(key, _self, new FencingToken(revision), value.ExpiresAt)
            {
                Revision = revision, AcquiredAt = now, Ttl = ttl,
            };
            _cache[key.Value] = lease;
            WriteSucceeded?.Invoke();
            ClusterLog.LeaseAcquired(_logger, key.Value, _self.Value, revision);
            return lease;
        }
        catch (KvConflictException)
        {
            // Another node won the race: report who holds it now.
            WriteSucceeded?.Invoke();
            var now = await TryReadAsync(key, ct).ConfigureAwait(false);
            return ClusterErrors.LeaseHeld(key, now?.Owner ?? default);
        }
        catch (KvUnavailableException)
        {
            WriteFailed?.Invoke();
            return ClusterErrors.NoQuorum();
        }
    }

    public async ValueTask<Result<Lease>> RenewAsync(Lease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.Owner != _self)
        {
            return ClusterErrors.LeaseLost(lease.Key);
        }

        var now = _time.GetUtcNow();
        var ttl = lease.Ttl > TimeSpan.Zero ? lease.Ttl : _settings.LeaseTtl;
        var value = new LeaseValue(_self.Value, now + ttl, lease.AcquiredAt, lease.Token.Value, (long)ttl.TotalMilliseconds);
        try
        {
            var revision = await _kv.UpdateAsync(lease.Key.Value, Serialize(value), lease.Revision, ct).ConfigureAwait(false);
            var renewed = lease with { ExpiresAt = value.ExpiresAt, Revision = revision };
            _cache[lease.Key.Value] = renewed;
            WriteSucceeded?.Invoke();
            return renewed;
        }
        catch (KvConflictException)
        {
            WriteSucceeded?.Invoke();
            var stored = await TryReadAsync(lease.Key, ct).ConfigureAwait(false);
            if (stored is not null && stored.Owner == _self && stored.Token == lease.Token)
            {
                // An earlier renewal was stored but its acknowledgement was lost: adopt it.
                return stored with { Ttl = ttl };
            }

            _cache.TryRemove(new KeyValuePair<string, Lease>(lease.Key.Value, lease));
            ClusterLog.LeaseLost(_logger, lease.Key.Value, _self.Value);
            return ClusterErrors.LeaseLost(lease.Key);
        }
        catch (KvUnavailableException)
        {
            WriteFailed?.Invoke();
            return ClusterErrors.NoQuorum();
        }
    }

    public async ValueTask ReleaseAsync(Lease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        try
        {
            await _kv.DeleteAsync(lease.Key.Value, lease.Revision, ct).ConfigureAwait(false);
            _cache.TryRemove(lease.Key.Value, out _);
            WriteSucceeded?.Invoke();
        }
        catch (KvConflictException)
        {
            // Renewed meanwhile (the caller holds an older copy) or taken by another node: delete only our own.
            var stored = await TryReadAsync(lease.Key, ct).ConfigureAwait(false);
            if (stored is not null && stored.Owner == _self && stored.Token == lease.Token)
            {
                await ReleaseAsync(stored, ct).ConfigureAwait(false);
            }
        }
        catch (KvUnavailableException)
        {
            // Not released: it expires on its own after the TTL.
            WriteFailed?.Invoke();
        }
    }

    public IReadOnlyList<Lease> List(string prefix) =>
        [.. _cache.Values.Where(l => l.Key.Value.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(l => l.Key.Value, StringComparer.Ordinal)];

    public Lease? Find(LeaseKey key) => _cache.TryGetValue(key.Value, out var lease) ? lease : null;

    public async IAsyncEnumerable<LeaseChange> WatchAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        var filter = prefix.Length > 0 && prefix.EndsWith('.') ? prefix + ">" : ">";
        await foreach (var entry in _kv.WatchAsync(filter, ct).ConfigureAwait(false))
        {
            if (!entry.Key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var key = new LeaseKey(entry.Key);
            var lease = entry.Deleted ? null : Decode(key, entry);
            yield return new LeaseChange(key, lease);
        }
    }

    /// <summary>Follows every change of <c>wp_leases</c> into the cache of <see cref="Find"/> until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task FollowAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var change in WatchAsync(string.Empty, ct).ConfigureAwait(false))
                {
                    Apply(change);
                }
            }
            catch (KvUnavailableException)
            {
                await Task.Delay(_settings.RenewInterval, _time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Applies a watched change to the cache.</summary>
    /// <param name="change">The change.</param>
    public void Apply(LeaseChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Current is null)
        {
            _cache.TryRemove(change.Key.Value, out _);
            return;
        }

        _cache.AddOrUpdate(change.Key.Value, change.Current, (_, old) => old.Revision > change.Current.Revision ? old : change.Current);
    }

    internal static Lease? Decode(LeaseKey key, KvEntry entry)
    {
        try
        {
            var value = JsonSerializer.Deserialize(entry.Value.Span, ClusterJsonContext.Default.LeaseValue);
            if (value is null || value.Owner == Guid.Empty)
            {
                return null;
            }

            return new Lease(key, NodeId.From(value.Owner), new FencingToken(value.Token ?? entry.Revision), value.ExpiresAt)
            {
                Revision = entry.Revision,
                AcquiredAt = value.AcquiredAt,
                Ttl = TimeSpan.FromMilliseconds(value.TtlMs),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static byte[] Serialize(LeaseValue value) => JsonSerializer.SerializeToUtf8Bytes(value, ClusterJsonContext.Default.LeaseValue);

    private async ValueTask<Lease?> TryReadAsync(LeaseKey key, CancellationToken ct)
    {
        try
        {
            var entry = await _kv.GetAsync(key.Value, ct).ConfigureAwait(false);
            var lease = entry is null || entry.Deleted ? null : Decode(key, entry);
            if (lease is null)
            {
                _cache.TryRemove(key.Value, out _);
            }
            else
            {
                _cache[key.Value] = lease;
            }

            return lease;
        }
        catch (KvUnavailableException)
        {
            return null;
        }
    }
}
