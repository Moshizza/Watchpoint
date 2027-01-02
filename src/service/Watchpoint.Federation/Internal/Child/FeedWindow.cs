using System.Diagnostics.CodeAnalysis;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>
/// The batches of one way that are on their way (spec FED §5): a few are sent before the central has stored the first, and no more. So a central that stores slowly holds back this way of this
/// link and nothing else.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The semaphore makes no wait handle; a late answer must not fail.")]
internal sealed class FeedWindow(LinkSession session, string log, string incarnation, SemaphoreSlim sending)
{
    /// <summary>So many batches may wait for the central.</summary>
    public const int MaxOpen = 8;

    private readonly Lock _gate = new();
    private readonly LinkedList<ulong> _open = new();
    private readonly SemaphoreSlim _room = new(MaxOpen);

    public string Incarnation => incarnation;

    /// <summary>Waits for room, and only then makes what is sent: nothing that was made waits here while the rights to it are taken away.</summary>
    /// <param name="make">Makes the batch and the place after it, or nothing.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether something was sent.</returns>
    public async Task<bool> SendAsync(Func<(Batch Batch, long Upto)?> make, CancellationToken ct)
    {
        await _room.WaitAsync(ct).ConfigureAwait(false);
        LinkedListNode<ulong>? open = null;
        var held = false;
        try
        {
            await sending.WaitAsync(ct).ConfigureAwait(false);
            held = true;
            if (make() is not var (batch, upto))
            {
                return false;
            }

            batch.Upto = new Position { Log = log, Incarnation = incarnation, Position_ = (ulong)upto };
            lock (_gate)
            {
                // Before it is sent: the answer can be faster than what comes after.
                open = _open.AddLast((ulong)upto);
            }

            await session.SendAsync(new Envelope { Batch = batch }, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            TakeBack(open);
            throw;
        }
        finally
        {
            if (held)
            {
                sending.Release();
            }

            if (open is null)
            {
                _room.Release();
            }
        }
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
            while (_open.First is { } first && first.Value <= position.Position_)
            {
                _open.RemoveFirst();
                _room.Release();
            }
        }
    }

    /// <summary>What was not handed over waits for no answer.</summary>
    private void TakeBack(LinkedListNode<ulong>? open)
    {
        lock (_gate)
        {
            if (open?.List is not null)
            {
                _open.Remove(open);
                _room.Release();
            }
        }
    }
}
