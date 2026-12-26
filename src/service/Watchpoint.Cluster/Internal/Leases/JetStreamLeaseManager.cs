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
/// is the fencing token, kept in the value by every renewal.
/// <para>
/// Only an acknowledged write is proof of a majority. The stream leader checks the expected revision before it replicates,
/// so one that is cut off keeps answering conflicts, and any replica answers reads: a conflict or a read never counts for
/// the quorum and never extends a lease (T9.02c).
/// </para>
/// </summary>
internal sealed class JetStreamLeaseManager : ILeaseManager
{
    private readonly IClusterKv _kv;
    private readonly NodeId _self;
    private readonly ClusterSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, Lease> _cache = new(StringComparer.Ordinal);

    // The revision of the last release the watch showed.
    private readonly ConcurrentDictionary<string, ulong> _released = new(StringComparer.Ordinal);

    public JetStreamLeaseManager(IClusterKv kv, NodeId self, ClusterSettings settings, TimeProvider time, ILogger logger)
    {
        _kv = kv;
        _self = self;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    /// <summary>Raised after every acknowledged write of this node (the quorum monitor's signal), never after a conflict.</summary>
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
            // Any replica answers a read, also one that is behind: the release that the watch showed is newer than what it says.
            if (_released.TryGetValue(key.Value, out var released) && (current is null || current.Revision < released))
            {
                current = new KvEntry(key.Value, ReadOnlyMemory<byte>.Empty, released, Deleted: true);
            }

            ulong revision;
            if (current is null)
            {
                revision = await _kv.CreateAsync(key.Value, Serialize(value), ct).ConfigureAwait(false);
            }
            else if (current.Deleted)
            {
                // Not a create: for a released key that reads the revision once more, from any replica.
                revision = await _kv.UpdateAsync(key.Value, Serialize(value), current.Revision, ct).ConfigureAwait(false);
            }
            else
            {
                var held = Decode(key, current);
                if (held is not null && held.Owner != _self && held.ExpiresAt >= now - _settings.MaxClockSkew)
                {
                    Remember(held);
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
            // Another node won the race (or an isolated leader says so): report who holds it now.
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
            return await WriteRenewalAsync(lease, value, lease.Revision, ct).ConfigureAwait(false);
        }
        catch (KvConflictException)
        {
            var stored = await TryReadAsync(lease.Key, ct).ConfigureAwait(false);
            if (!IsSameLease(stored, lease))
            {
                _cache.TryRemove(new KeyValuePair<string, Lease>(lease.Key.Value, lease));
                ClusterLog.LeaseLost(_logger, lease.Key.Value, _self.Value);
                return ClusterErrors.LeaseLost(lease.Key);
            }

            return await RenewFromStoredAsync(lease, value, stored!.Revision, ct).ConfigureAwait(false);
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
            if (await TryDeleteAsync(lease.Key, lease.Revision, ct).ConfigureAwait(false))
            {
                return;
            }

            // Renewed meanwhile (the caller holds an older copy) or taken by another node: delete only our own, once. An
            // isolated leader answers conflicts for as long as it leads; the lease then expires on its own.
            var stored = await TryReadAsync(lease.Key, ct).ConfigureAwait(false);
            if (IsSameLease(stored, lease) && stored!.Revision > lease.Revision)
            {
                await TryDeleteAsync(lease.Key, stored.Revision, ct).ConfigureAwait(false);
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
            yield return new LeaseChange(key, lease) { Revision = entry.Revision };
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

    /// <summary>Raised when the watch shows that a lease was released.</summary>
    public event Action<LeaseKey>? Released;

    /// <summary>Applies a watched change to the cache.</summary>
    /// <param name="change">The change.</param>
    public void Apply(LeaseChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Current is null)
        {
            // The release first: a read that is behind is not remembered any more once the lease is gone from the cache.
            _released.AddOrUpdate(change.Key.Value, change.Revision, (_, old) => Math.Max(old, change.Revision));
            _cache.TryRemove(change.Key.Value, out _);
            Released?.Invoke(change.Key);
            return;
        }

        Remember(change.Current);
    }

    /// <summary>Puts a lease of another node into the cache, unless something newer is known: a replica that is behind answers reads too.</summary>
    private void Remember(Lease lease)
    {
        var key = lease.Key.Value;
        var kept = _cache.AddOrUpdate(key, lease, (_, old) => old.Revision > lease.Revision ? old : lease);
        if (ReferenceEquals(kept, lease) && _released.TryGetValue(key, out var released) && released > lease.Revision)
        {
            _cache.TryRemove(new KeyValuePair<string, Lease>(key, lease));
        }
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

    /// <summary>Returns whether a stored lease is the one this node acquired (same owner and token), whatever its revision.</summary>
    private static bool IsSameLease(Lease? stored, Lease lease) =>
        stored is not null && stored.Owner == lease.Owner && stored.Token == lease.Token;

    private async ValueTask<Lease> WriteRenewalAsync(Lease lease, LeaseValue value, ulong expectedRevision, CancellationToken ct)
    {
        var revision = await _kv.UpdateAsync(lease.Key.Value, Serialize(value), expectedRevision, ct).ConfigureAwait(false);
        var renewed = lease with { ExpiresAt = value.ExpiresAt, Revision = revision };
        _cache[lease.Key.Value] = renewed;
        WriteSucceeded?.Invoke();
        return renewed;
    }

    /// <summary>
    /// Renews again after a conflict on a lease that still reads as this node's: an earlier renewal was probably stored and
    /// its acknowledgement lost. What was read is not proof (see the class remarks), so only its revision is used, for a new
    /// compare-and-set, sent only before the deadline of the last acknowledged write. Until one is acknowledged the lease keeps
    /// that deadline; the new expiry counts from before the first attempt.
    /// </summary>
    private async ValueTask<Result<Lease>> RenewFromStoredAsync(Lease lease, LeaseValue value, ulong storedRevision, CancellationToken ct)
    {
        if (storedRevision <= lease.Revision || _time.GetUtcNow() >= lease.ExpiresAt - _settings.MaxClockSkew)
        {
            return ClusterErrors.NoQuorum();
        }

        try
        {
            return await WriteRenewalAsync(lease, value, storedRevision, ct).ConfigureAwait(false);
        }
        catch (KvConflictException)
        {
            return ClusterErrors.NoQuorum();
        }
        catch (KvUnavailableException)
        {
            WriteFailed?.Invoke();
            return ClusterErrors.NoQuorum();
        }
    }

    /// <summary>Deletes a revision of a lease.</summary>
    /// <returns><see langword="false"/> on a conflict.</returns>
    private async ValueTask<bool> TryDeleteAsync(LeaseKey key, ulong revision, CancellationToken ct)
    {
        try
        {
            await _kv.DeleteAsync(key.Value, revision, ct).ConfigureAwait(false);
        }
        catch (KvConflictException)
        {
            return false;
        }

        _cache.TryRemove(key.Value, out _);
        WriteSucceeded?.Invoke();
        return true;
    }

    /// <summary>Reads a lease; the answer may be stale or unproven, so this node's own lease is not taken into the cache.</summary>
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
            else if (lease.Owner != _self)
            {
                Remember(lease);
            }

            return lease;
        }
        catch (KvUnavailableException)
        {
            return null;
        }
    }
}
