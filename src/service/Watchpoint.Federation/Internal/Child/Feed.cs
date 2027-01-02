using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>One way of a child (spec FED §5): it sends by itself, so that a flood on one never holds back another.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The source has no handle and no timer.")]
internal abstract class Feed(LinkSession session, string name, Func<Outgoing?> current, TimeProvider time, ILogger logger)
{
    /// <summary>From this size on a batch is sent without waiting for more.</summary>
    public const int MaxBytes = 1_000_000;

    /// <summary>A bigger item would not fit into a message with others, and would end the session each time it is sent.</summary>
    public const int MaxItemBytes = 2_500_000;

    /// <summary>So many ids are in one item.</summary>
    public const int MaxIds = 1_000;

    private static readonly TimeSpan _again = TimeSpan.FromSeconds(5);

    private CancellationTokenSource _look = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private volatile FeedWindow? _window;

    /// <summary>Gets the name of the way in a <see cref="Position"/>.</summary>
    protected string Name => name;

    /// <summary>Gets whether anything may leave now.</summary>
    protected bool Allowed => current() is not null;

    protected LinkSession Session => session;

    protected ILogger Logger => logger;

    protected TimeProvider Time => time;

    /// <summary>Gives up what is being sent, and begins anew with all that is now.</summary>
    public void Restart() => Volatile.Read(ref _look).Cancel();

    /// <summary>The identity of the link sees something else than before. What is made from now on is made for that; what the central has is brought in line.</summary>
    public abstract void SightChanged();

    /// <summary>Waits until everything that is being made now is on its way: what is sent after that comes behind it.</summary>
    public async Task PassedAsync(CancellationToken ct)
    {
        await _sending.WaitAsync(ct).ConfigureAwait(false);
        _sending.Release();
    }

    public virtual void Stored(Position position)
    {
        if (position.Log == name)
        {
            _window?.Stored(position);
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            // It has no handle and no timer, and who restarts this may still hold an old one: nobody disposes it.
#pragma warning disable CA2000
            var look = new CancellationTokenSource();
#pragma warning restore CA2000
            await using var ends = ct.Register(look.Cancel).ConfigureAwait(false);
            Volatile.Write(ref _look, look);
            try
            {
                await SendAsync(look.Token).ConfigureAwait(false);
                await Task.Delay(_again, time, look.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && look.IsCancellationRequested)
            {
                // Begins anew.
            }
#pragma warning disable CA1031 // Whatever the log or a reader says: the link stands, and this site tries again.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                FederationLog.FeedFailed(logger, ex, session.Entry.Link.Id.Value, name);
                await Task.Delay(_again, time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Sends until something asks for a new look at where it stands.</summary>
    protected abstract Task SendAsync(CancellationToken ct);

    /// <summary>Sends pieces in their order, as many in a batch as fit. Each is made with what may leave at the moment its batch does.</summary>
    /// <param name="incarnation">What the places count in.</param>
    /// <param name="pieces">What makes the items, each with the place after it.</param>
    /// <param name="upto">The place after all of them.</param>
    /// <param name="always">Tells the place also when there is no item.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether something was sent; <see langword="null"/> when nothing may leave any more.</returns>
    protected async Task<bool?> SendAsync(string incarnation, IEnumerable<Piece> pieces, Func<long> upto, bool always, CancellationToken ct)
    {
        var window = Window(incarnation);
        using var all = pieces.GetEnumerator();
        var (more, allowed, sent) = (all.MoveNext(), true, false);
        List<Item> made = [];
        do
        {
            sent |= await window.SendAsync(Make, ct).ConfigureAwait(false);
        }
        while (more && allowed);

        return allowed ? sent : null;

        (Batch, long)? Make()
        {
            if (current() is not { } outgoing)
            {
                allowed = false;
                return null;
            }

            var (batch, size, after) = (new Batch { End = (ulong)End }, 0, 0L);
            while (more && size < MaxBytes)
            {
                made.Clear();
                all.Current.Make(outgoing, made);
                foreach (var item in made)
                {
                    if (item.CalculateSize() is var bytes && bytes > MaxItemBytes)
                    {
                        FederationLog.ItemTooLarge(logger, item.Id, bytes, session.Entry.Link.Id.Value);
                        continue;
                    }

                    batch.Items.Add(item);
                    size += bytes;
                }

                after = all.Current.After();
                more = all.MoveNext();
            }

            return batch.Items.Count > 0 || always ? (batch, more ? after : upto()) : null;
        }
    }

    /// <summary>Gets the last place of the log, as far as this way knows it; 0 for what is no log.</summary>
    protected virtual long End => 0;

    /// <summary>The window of an incarnation: what is on its way still counts when this begins anew.</summary>
    protected FeedWindow Window(string incarnation) => _window is { } window && window.Incarnation == incarnation ? window : _window = new FeedWindow(session, name, incarnation, _sending);

    protected static IEnumerable<Guid[]> Cut(IEnumerable<Guid> ids) => ids.Chunk(MaxIds);

    /// <param name="Make">Adds the items to what is sent.</param>
    /// <param name="After">The place after them.</param>
    protected readonly record struct Piece(Action<Outgoing, List<Item>> Make, Func<long> After);
}
