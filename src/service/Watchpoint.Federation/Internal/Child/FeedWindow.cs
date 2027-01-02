using System.Diagnostics.CodeAnalysis;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>
/// The batches of one log on their way (spec FED §5): a few are sent before the central has stored the first, and no more. So a central that stores slowly holds back this log of this
/// link and nothing else.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The semaphore makes no wait handle; a late answer must not fail.")]
internal sealed class FeedWindow(LinkSession session, string log, string incarnation)
{
    /// <summary>So many batches may wait for the central.</summary>
    public const int MaxOpen = 8;

    /// <summary>From this size on a batch is sent without waiting for more; one item is never cut.</summary>
    public const int MaxBytes = 1_000_000;

    public string Incarnation => incarnation;

    private readonly Lock _gate = new();
    private readonly Queue<ulong> _open = new();
    private readonly SemaphoreSlim _room = new(MaxOpen);

    /// <summary>Sends items in their order.</summary>
    /// <param name="items">Each with the place after it.</param>
    /// <param name="upto">The place after all of them.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task SendAsync(IEnumerable<(Item Item, long After)> items, long upto, CancellationToken ct)
    {
        var (batch, size) = (new Batch(), 0);
        var last = 0L;
        foreach (var (item, after) in items)
        {
            var bytes = item.CalculateSize();
            if (size > 0 && size + bytes > MaxBytes)
            {
                await SendAsync(batch, last, ct).ConfigureAwait(false);
                (batch, size) = (new Batch(), 0);
            }

            batch.Items.Add(item);
            (size, last) = (size + bytes, after);
        }

        await SendAsync(batch, upto, ct).ConfigureAwait(false);
    }

    /// <summary>The central has stored everything up to a place.</summary>
    public void Stored(Position position)
    {
        if (!string.Equals(position.Incarnation, incarnation, StringComparison.Ordinal))
        {
            return;
        }

        lock (_gate)
        {
            while (_open.TryPeek(out var first) && first <= position.Position_)
            {
                _open.Dequeue();
                _room.Release();
            }
        }
    }

    private async Task SendAsync(Batch batch, long upto, CancellationToken ct)
    {
        await _room.WaitAsync(ct).ConfigureAwait(false);
        batch.Upto = new Position { Log = log, Incarnation = incarnation, Position_ = (ulong)upto };
        lock (_gate)
        {
            _open.Enqueue((ulong)upto);
        }

        await session.SendAsync(new Envelope { Batch = batch }, ct).ConfigureAwait(false);
    }
}
