using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>One way of a child (spec FED §5): it sends by itself, so that a flood on one never holds back another.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The source has no handle and no timer.")]
internal abstract class Feed(LinkSession session, string name, TimeProvider time, ILogger logger)
{
    private static readonly TimeSpan _again = TimeSpan.FromSeconds(5);

    private CancellationTokenSource _look = new();
    private TaskCompletionSource _begins = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile FeedWindow? _window;

    /// <summary>Gets the name of the way in a <see cref="Position"/>.</summary>
    protected string Name => name;

    protected LinkSession Session => session;

    protected ILogger Logger => logger;

    /// <summary>What may leave has changed: what is being sent is given up, and it begins anew with all that is now.</summary>
    public void Restart() => Volatile.Read(ref _look).Cancel();

    /// <summary>The same, and waits until nothing of before is sent any more.</summary>
    public async Task RestartAsync(CancellationToken ct)
    {
        var begins = Volatile.Read(ref _begins).Task;
        Restart();
        await begins.WaitAsync(ct).ConfigureAwait(false);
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
            Interlocked.Exchange(ref _begins, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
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

    /// <summary>The window of an incarnation: what is on its way still counts when this begins anew.</summary>
    protected FeedWindow Window(string incarnation) =>
        _window is { } window && window.Incarnation == incarnation ? window : _window = new FeedWindow(session, name, incarnation);
}
