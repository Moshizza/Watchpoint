using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Internal.Leases;

/// <summary>A lease this node holds and keeps renewed; <see cref="Lost"/> is cancelled when it is lost.</summary>
internal sealed class LeaseHandle : IDisposable
{
    private readonly CancellationTokenSource _lost;
    private readonly TimeProvider _time;
    private readonly TimeSpan _skew;
    private Lease _lease;
    private long _deadlineTicks;

    internal LeaseHandle(Lease lease, TimeSpan maxClockSkew, TimeProvider time)
    {
        _lease = lease;
        _time = time;
        _skew = maxClockSkew;
        _deadlineTicks = DeadlineOf(lease).UtcTicks;
        _lost = new CancellationTokenSource(Remaining(), time);
        Lost = _lost.Token;
    }

    /// <summary>Gets the key.</summary>
    public LeaseKey Key => _lease.Key;

    /// <summary>Gets the fencing token.</summary>
    public FencingToken Token => _lease.Token;

    /// <summary>Gets the lease as last renewed.</summary>
    public Lease Lease => Volatile.Read(ref _lease);

    /// <summary>Gets the time the last successful renewal was written (its expiry minus its TTL).</summary>
    public DateTimeOffset LastRenewal => Lease.ExpiresAt - Lease.Ttl;

    /// <summary>
    /// Gets the local deadline (spec CLU §5): the stored expiry minus the clock skew allowance, i.e. the time the last stored
    /// renewal was <em>sent</em> + TTL − skew. Taken from the stored lease, not from when its answer arrived, so a late
    /// answer (or an adopted earlier write) never stretches it past the point another node may take the lease.
    /// </summary>
    public DateTimeOffset Deadline => new(Interlocked.Read(ref _deadlineTicks), TimeSpan.Zero);

    /// <summary>Gets a token cancelled when the lease is lost, reaches its local deadline, or is released.</summary>
    public CancellationToken Lost { get; }

    /// <summary>
    /// Gets a value indicating whether the lease is still held. Checks the deadline against the clock as well as
    /// <see cref="Lost"/>, whose timer can fire late on a starved thread pool.
    /// </summary>
    public bool IsHeld => !Lost.IsCancellationRequested && _time.GetUtcNow() < Deadline;

    /// <summary>Gets the turn of the one write to the store at a time: a release needs the revision of the renewal under way.</summary>
    internal SemaphoreSlim Turn { get; } = new(1, 1);

    internal void Renewed(Lease lease)
    {
        Volatile.Write(ref _lease, lease);
        if (Lost.IsCancellationRequested)
        {
            return;
        }

        Interlocked.Exchange(ref _deadlineTicks, DeadlineOf(lease).UtcTicks);
        try
        {
            _lost.CancelAfter(Remaining());
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private DateTimeOffset DeadlineOf(Lease lease) => lease.ExpiresAt - _skew;

    private TimeSpan Remaining()
    {
        var remaining = Deadline - _time.GetUtcNow();
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    internal void Drop()
    {
        try
        {
            _lost.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose() => _lost.Dispose();
}

/// <summary>
/// Renews every held lease each <see cref="ClusterSettings.RenewInterval"/> (spec CLU §5), with at most
/// <see cref="ClusterSettings.RenewalConcurrency"/> compare-and-sets in flight (ADR-001: 5,000 leases in about 100 ms).
/// A lease taken by another node is dropped at once; a lease that cannot be renewed is dropped by its local deadline,
/// before it expires for the other nodes.
/// </summary>
internal sealed class LeaseRenewer
{
    private readonly ILeaseManager _leases;
    private readonly ClusterSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, LeaseHandle> _held = new(StringComparer.Ordinal);

    public LeaseRenewer(ILeaseManager leases, ClusterSettings settings, TimeProvider time, ILogger logger)
    {
        _leases = leases;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    /// <summary>Raised when a held lease is lost (taken, deadline, quorum loss), not when it is released.</summary>
    public event Action<LeaseHandle>? Lost;

    /// <summary>Gets the held leases.</summary>
    public ICollection<LeaseHandle> Held => _held.Values;

    /// <summary>Returns the handle of a held lease.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The handle, or <see langword="null"/>.</returns>
    public LeaseHandle? Find(LeaseKey key) => _held.TryGetValue(key.Value, out var handle) && handle.IsHeld ? handle : null;

    /// <summary>Acquires a lease and keeps it renewed.</summary>
    /// <param name="key">The key.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The handle, or the error of <see cref="ILeaseManager.TryAcquireAsync"/>.</returns>
    public async ValueTask<Result<LeaseHandle>> AcquireAsync(LeaseKey key, CancellationToken ct)
    {
        if (Find(key) is { } existing)
        {
            return existing;
        }

        var acquired = await _leases.TryAcquireAsync(key, _settings.LeaseTtl, ct).ConfigureAwait(false);
        if (!acquired.TryGetValue(out var lease, out var error))
        {
            return error;
        }

        var handle = new LeaseHandle(lease, _settings.MaxClockSkew, _time);
        _held[key.Value] = handle;
        handle.Lost.Register(() => OnLost(handle));
        return handle;
    }

    /// <summary>Releases a held lease.</summary>
    /// <param name="handle">The handle.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the release was attempted.</returns>
    public async ValueTask ReleaseAsync(LeaseHandle handle, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!_held.TryRemove(new KeyValuePair<string, LeaseHandle>(handle.Key.Value, handle)))
        {
            return;
        }

        handle.Drop();
        // A renewal under way makes the revision known here an old one: the delete would be refused, and the lease stay until it expires.
        await handle.Turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _leases.ReleaseAsync(handle.Lease, ct).ConfigureAwait(false);
        }
        finally
        {
            handle.Turn.Release();
        }

        ClusterLog.LeaseReleased(_logger, handle.Key.Value);
        handle.Dispose();
    }

    /// <summary>Drops every held lease without releasing it (quorum lost: the store cannot be written anyway).</summary>
    public void DropAll()
    {
        foreach (var handle in _held.Values)
        {
            handle.Drop();
        }
    }

    /// <summary>Runs one renewal round over every held lease.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of leases renewed.</returns>
    public async Task<int> RenewAllAsync(CancellationToken ct)
    {
        var renewed = 0;
        using var attempt = new CancellationTokenSource(_settings.RenewInterval, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, attempt.Token);
        await Parallel.ForEachAsync(
            _held.Values.ToArray(),
            new ParallelOptions { MaxDegreeOfParallelism = _settings.RenewalConcurrency, CancellationToken = ct },
            async (handle, _) =>
            {
                try
                {
                    await handle.Turn.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    if (handle.IsHeld && await RenewAsync(handle, linked.Token, ct).ConfigureAwait(false))
                    {
                        Interlocked.Increment(ref renewed);
                    }
                }
                finally
                {
                    handle.Turn.Release();
                }
            }).ConfigureAwait(false);
        return renewed;
    }

    private async ValueTask<bool> RenewAsync(LeaseHandle handle, CancellationToken attempt, CancellationToken ct)
    {
        Result<Lease> result;
        try
        {
            result = await _leases.RenewAsync(handle.Lease, attempt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // No answer within the round: retried next round; the local deadline stops the work if it lasts.
            return false;
        }

        if (result.TryGetValue(out var lease, out var error))
        {
            handle.Renewed(lease);
            return true;
        }

        if (error.Code.Value == ClusterErrors.LeaseLostCode)
        {
            handle.Drop();
        }

        return false;
    }

    /// <summary>Renews every <see cref="ClusterSettings.RenewInterval"/> until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_settings.RenewInterval, _time);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            await RenewAllAsync(ct).ConfigureAwait(false);
        }
    }

    private void OnLost(LeaseHandle handle)
    {
        if (!_held.TryRemove(new KeyValuePair<string, LeaseHandle>(handle.Key.Value, handle)))
        {
            return; // released
        }

        if (_time.GetUtcNow() >= handle.Deadline)
        {
            ClusterLog.LeaseDeadline(_logger, handle.Key.Value);
        }

        Lost?.Invoke(handle);
    }
}
