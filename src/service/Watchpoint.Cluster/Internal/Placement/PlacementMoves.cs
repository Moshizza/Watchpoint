using System.Text.Json;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;

namespace Watchpoint.Cluster.Internal.Placement;

/// <summary>
/// The moves of the cluster (spec CLU §9), one entry of <c>wp_placement</c> that every node follows: whoever decides writes it with the revision it read, so of
/// two nodes that decide at once one loses, and the limits hold for the whole cluster. The node a move is about gives the lease away; the one it names takes it.
/// </summary>
internal sealed class PlacementMoves(IClusterKv kv, ClusterSettings settings, TimeProvider time)
{
    /// <summary>How long a move may take; then it is forgotten: its nodes may be gone.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private const string Entry = "moves";

    private readonly Lock _gate = new();
    private volatile Stored _stored = new([], 0);

    /// <summary>Raised when the moves changed.</summary>
    public event Action? Changed;

    /// <summary>Gets the moves to do and those done a while ago, the oldest first.</summary>
    public IReadOnlyList<MoveValue> All => _stored.Moves;

    /// <summary>The move of a lease that is not done yet.</summary>
    /// <param name="key">The lease key.</param>
    /// <param name="lease">The lease as it is now, or <see langword="null"/> when it is free.</param>
    /// <returns>The move, or <see langword="null"/>.</returns>
    public MoveValue? Pending(LeaseKey key, Lease? lease) => _stored.Moves.LastOrDefault(m => m.Key == key.Value && IsPending(m, lease));

    /// <summary>Whether a move is still to do: it is recent, and the lease is the one it was decided for, or released.</summary>
    /// <param name="move">The move.</param>
    /// <param name="lease">The lease as it is now.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    public bool IsPending(MoveValue move, Lease? lease) =>
        time.GetUtcNow() - move.At < Timeout && (lease is null || (lease.Owner.Value == move.From && lease.Token.Value == move.Token));

    /// <summary>Adds moves, and drops those that matter no more, unless somebody wrote meanwhile.</summary>
    /// <param name="moves">The moves.</param>
    /// <param name="keep">Which of the others stay, as long as they matter.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns><see langword="true"/> when written.</returns>
    public async Task<bool> TryAddAsync(IEnumerable<MoveValue> moves, Func<MoveValue, bool> keep, CancellationToken ct)
    {
        var read = _stored;
        List<MoveValue> next = [.. read.Moves.Where(m => time.GetUtcNow() - m.At < (m.Drain ? Timeout : settings.Rebalance.Rest) && keep(m)), .. moves];
        var value = JsonSerializer.SerializeToUtf8Bytes(new MovesValue(next), ClusterJsonContext.Default.MovesValue);
        try
        {
            var revision = read.Revision == 0
                ? await kv.CreateAsync(Entry, value, ct).ConfigureAwait(false)
                : await kv.UpdateAsync(Entry, value, read.Revision, ct).ConfigureAwait(false);
            Apply(new KvEntry(Entry, value, revision, false));
            return true;
        }
        catch (Exception ex) when (ex is KvConflictException or KvUnavailableException)
        {
            return false;
        }
    }

    /// <summary>Reads the entry again after a write that was refused.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when read, or when the store did not answer.</returns>
    public async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            if (await kv.GetAsync(Entry, ct).ConfigureAwait(false) is { } entry)
            {
                Apply(entry);
            }
        }
        catch (KvUnavailableException)
        {
        }
    }

    /// <summary>Follows the entry until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task FollowAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var entry in kv.WatchAsync(Entry, ct).ConfigureAwait(false))
                {
                    Apply(entry);
                }
            }
            catch (KvUnavailableException)
            {
                await Task.Delay(settings.RenewInterval, time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Takes a watched or written entry; an older one than the last changes nothing.</summary>
    /// <param name="entry">The entry.</param>
    public void Apply(KvEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Key != Entry || entry.Revision <= _stored.Revision)
        {
            return;
        }

        IReadOnlyList<MoveValue> moves = [];
        try
        {
            moves = entry.Deleted ? [] : JsonSerializer.Deserialize(entry.Value.Span, ClusterJsonContext.Default.MovesValue)?.Moves ?? [];
        }
        catch (JsonException)
        {
            // Not readable (another version): as if there were none, and the next write replaces it.
        }

        // The watch and the writer come here: the older of two entries must not be the one that stays, or every later write of this node is refused.
        lock (_gate)
        {
            if (entry.Revision <= _stored.Revision)
            {
                return;
            }

            _stored = new Stored(moves, entry.Deleted ? 0 : entry.Revision);
        }

        Changed?.Invoke();
    }

    private sealed record Stored(IReadOnlyList<MoveValue> Moves, ulong Revision);
}
