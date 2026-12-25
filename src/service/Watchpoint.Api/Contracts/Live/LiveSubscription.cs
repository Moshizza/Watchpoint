using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Contracts.Live;

/// <summary>What every subscription of a <see cref="LiveFeed{T}"/> has in common, whatever the change.</summary>
public abstract class LiveSubscription : ILiveSubscription
{
    private protected LiveSubscription()
    {
    }

    /// <summary>Gets a value indicating whether every change published so far was handled.</summary>
    public abstract bool IsUpToDate { get; }

    /// <inheritdoc />
    public abstract ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct);

    /// <inheritdoc />
    public abstract ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct);

    /// <inheritdoc />
    public abstract ValueTask ResyncAsync(string reason, CancellationToken ct);

    /// <inheritdoc />
    public abstract ValueTask DisposeAsync();
}

/// <summary>
/// A subscription that keeps the order rules of spec API §8.4, so that no update is lost:
/// <list type="bullet">
/// <item>changes arrive in sequence order, one at a time, on a task of the subscription and not on the producer's thread;</item>
/// <item>a snapshot, a filter change and a delta take turns: what is read first is queued first, and an older state never
/// replaces a newer one;</item>
/// <item>a change the snapshot already holds is not sent again;</item>
/// <item>a subscription that falls too far behind, or fails to deliver a change, gets a fresh snapshot; while that one fails it is
/// asked again after 1, 2, 4… 60 s, or with the next change.</item>
/// </list>
/// No lock is held while the data is read or a message is queued; only this subscription waits.
/// </summary>
/// <typeparam name="T">What changed.</typeparam>
/// <param name="feed">The changes of the topic.</param>
/// <param name="sink">Where the messages go.</param>
[SuppressMessage("Reliability", "CA2213:Disposable fields should be disposed", Justification = "The turn has no wait handle to release, and a resync may still ask for it.")]
public abstract class LiveSubscription<T>(LiveFeed<T> feed, ILiveSink sink) : LiveSubscription
{
    private const string RightsChanged = "rightsChanged";
    private static readonly TimeSpan _firstWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _longestWait = TimeSpan.FromSeconds(60);
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private LiveListener<LiveChange<T>>? _listener;
    private Task _pump = Task.CompletedTask;
    private long _position;

    /// <summary>The client misses something: only a snapshot helps. Changed in turn only, as <see cref="_healing"/>.</summary>
    private bool _incomplete;
    private bool _healing;
    private Task _healer = Task.CompletedTask;
    private CancellationToken _stopping;
    private volatile bool _disposed;

    /// <summary>Gets where the messages go.</summary>
    protected ILiveSink Sink => sink;

    /// <inheritdoc />
    public override bool IsUpToDate => Interlocked.Read(ref _position) >= feed.LastSequence;

    /// <inheritdoc />
    public override async ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
    {
        // Before the snapshot is read, so no change between the two is lost.
        _stopping = _stop.Token;
        _listener = feed.Listen();
        if (_disposed)
        {
            _listener.Dispose(); // Closed while it started.
        }

        await InTurnAsync(() => SnapshotAsync(null, ct), ct).ConfigureAwait(false);
        var sequence = Interlocked.Read(ref _position);
        if (!_disposed)
        {
            _pump = Task.Run(() => PumpAsync(_listener), CancellationToken.None);
        }

        return new SubscribeOutcome(false, sequence);
    }

    /// <inheritdoc />
    public override ValueTask ResyncAsync(string reason, CancellationToken ct) =>
        // After a change of rights the client drops what it holds before anything is read: a read that fails, or takes long,
        // leaves nothing that may not be seen any more. Otherwise what is shown stays until the new snapshot is there.
        reason == RightsChanged ? RestartAsync(null, () => sink.Resync(reason), ct) : RestartAsync(reason, null, ct);

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener?.Dispose();
        await _pump.ConfigureAwait(false);
        await _healer.ConfigureAwait(false);
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Reads everything the filter selects, as snapshot items. Changes wait until it is queued.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The items.</returns>
    protected abstract ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct);

    /// <summary>
    /// Sends what a change means for this subscriber: at most one delta with <paramref name="sequence"/>
    /// (<see cref="LiveDeltaBatch"/> when several items change together), or <see cref="SendFreshSnapshotAsync"/>.
    /// </summary>
    /// <param name="sequence">The sequence of the change.</param>
    /// <param name="change">What changed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    protected abstract ValueTask DeliverAsync(long sequence, T change, CancellationToken ct);

    /// <summary>
    /// For <see cref="DeliverAsync"/> only, instead of a delta: everything the filter selects, when the change does not say which
    /// items it touched (a recovery). It replaces what the client shows, which stays on screen until then. The changes it already
    /// holds are not sent again, so several such changes waiting together give one snapshot.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    protected Task SendFreshSnapshotAsync(CancellationToken ct) => SnapshotAsync(null, ct);

    /// <summary>Applies <paramref name="change"/> (a new filter) and sends a complete snapshot, with no delta in between.</summary>
    /// <param name="reason">Tells the client to drop its state first (<see cref="ILiveSink.Resync"/>); <see langword="null"/> to replace it without.</param>
    /// <param name="change">What to change first; <see langword="null"/> for nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    protected async ValueTask RestartAsync(string? reason, Action? change, CancellationToken ct) =>
        await InTurnAsync(
            async () =>
            {
                change?.Invoke();
                try
                {
                    await SnapshotAsync(reason, ct).ConfigureAwait(false);
                }
                finally
                {
                    HealLater();
                }
            }, ct).ConfigureAwait(false);

    private async Task InTurnAsync(Func<Task> work, CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_disposed)
            {
                await work().ConfigureAwait(false);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task SnapshotAsync(string? reason, CancellationToken ct)
    {
        // The sequence before the data is read: a change after it arrives as a greater delta, one up to it is in the data.
        var sequence = feed.LastSequence;
        _incomplete = true;
        var items = await ReadSnapshotAsync(ct).ConfigureAwait(false);
        if (reason is not null)
        {
            sink.Resync(reason);
        }

        sink.SendSnapshot(sequence, items);
        _incomplete = false;
        Interlocked.Exchange(ref _position, Math.Max(_position, sequence));
    }

    private async Task PumpAsync(LiveListener<LiveChange<T>> listener)
    {
        try
        {
            while (await listener.Changes.WaitToReadAsync(_stopping).ConfigureAwait(false))
            {
                while (listener.Changes.TryRead(out var change))
                {
                    await InTurnAsync(() => HandleAsync(change), _stopping).ConfigureAwait(false);
                }

                if (listener.Overflowed)
                {
                    await InTurnAsync(HealAsync, _stopping).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    private async Task HandleAsync(LiveChange<T> change)
    {
        try
        {
            if (change.Sequence > _position && !_incomplete)
            {
                await DeliverAsync(change.Sequence, change.Value, _stopping).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // One change that cannot be delivered must not stop the ones after it: a snapshot replaces it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Failed(ex);
            _incomplete = true;
        }

        if (_incomplete)
        {
            await HealAsync().ConfigureAwait(false);
        }

        Interlocked.Exchange(ref _position, Math.Max(_position, change.Sequence));
    }

    /// <summary>The client misses a change: sends a fresh snapshot, and tries again later when the data cannot be read.</summary>
    private async Task HealAsync()
    {
        try
        {
            await SnapshotAsync("sequenceGap", _stopping).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // As above: the subscription lives on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Failed(ex);
        }

        HealLater();
    }

    /// <summary>
    /// Logs a failure, or stops when the subscription is closed. A cancellation of anything else (a read that timed out) is a
    /// failure like any other: taken for a stop, it would end the subscription and leave the client with an old list.
    /// </summary>
    private void Failed(Exception exception)
    {
        _stopping.ThrowIfCancellationRequested();
        feed.Failed(sink.SubscriptionId, exception);
    }

    /// <summary>Asks for the snapshot again with a back-off while the client still misses something; called in turn.</summary>
    private void HealLater()
    {
        if (_incomplete && !_healing && !_disposed)
        {
            _healing = true;
            _healer = Task.Run(HealLoopAsync, CancellationToken.None);
        }
    }

    private async Task HealLoopAsync()
    {
        try
        {
            for (var wait = _firstWait; ; wait = wait * 2 < _longestWait ? wait * 2 : _longestWait)
            {
                await Task.Delay(wait, feed.Time, _stopping).ConfigureAwait(false);
                var done = false;
                await InTurnAsync(
                    async () =>
                    {
                        if (_incomplete)
                        {
                            await HealAsync().ConfigureAwait(false);
                        }

                        done = !_incomplete;
                        _healing = !done;
                    }, _stopping).ConfigureAwait(false);
                if (done)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Stopped.
        }
    }
}

/// <summary>Several items that changed under one sequence, sent as one delta (spec API §8.4).</summary>
/// <param name="Items">The items.</param>
public sealed record LiveDeltaBatch(IReadOnlyList<object> Items) : ILiveDeltaBatch;
