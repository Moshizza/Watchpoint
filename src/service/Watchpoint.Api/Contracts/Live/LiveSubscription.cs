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
/// <item>a subscription that falls too far behind, or fails to deliver a change, gets a fresh snapshot.</item>
/// </list>
/// No lock is held while the data is read or a message is queued; only this subscription waits.
/// </summary>
/// <typeparam name="T">What changed.</typeparam>
/// <param name="feed">The changes of the topic.</param>
/// <param name="sink">Where the messages go.</param>
[SuppressMessage("Reliability", "CA2213:Disposable fields should be disposed", Justification = "The turn has no wait handle to release, and a resync may still ask for it.")]
public abstract class LiveSubscription<T>(LiveFeed<T> feed, ILiveSink sink) : LiveSubscription
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private LiveListener<LiveChange<T>>? _listener;
    private Task _pump = Task.CompletedTask;
    private long _position;
    private bool _incomplete;
    private volatile bool _disposed;

    /// <summary>Gets where the messages go.</summary>
    protected ILiveSink Sink => sink;

    /// <inheritdoc />
    public override bool IsUpToDate => Interlocked.Read(ref _position) >= feed.LastSequence;

    /// <inheritdoc />
    public override async ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
    {
        // Before the snapshot is read, so no change between the two is lost.
        var stop = _stop.Token;
        _listener = feed.Listen();
        await InTurnAsync(() => SnapshotAsync(null, ct), ct).ConfigureAwait(false);
        var sequence = Interlocked.Read(ref _position);
        if (!_disposed)
        {
            _pump = Task.Run(() => PumpAsync(_listener, stop), CancellationToken.None);
        }

        return new SubscribeOutcome(false, sequence);
    }

    /// <inheritdoc />
    public override ValueTask ResyncAsync(string reason, CancellationToken ct) => RestartAsync(reason, null, ct);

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
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Reads everything the filter selects, as snapshot items. Changes wait until it is queued.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The items.</returns>
    protected abstract ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct);

    /// <summary>
    /// Sends what a change means for this subscriber: at most one delta with <paramref name="sequence"/>
    /// (<see cref="LiveDeltaBatch"/> when several items change together).
    /// </summary>
    /// <param name="sequence">The sequence of the change.</param>
    /// <param name="change">What changed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    protected abstract ValueTask DeliverAsync(long sequence, T change, CancellationToken ct);

    /// <summary>Called after each change, also one the snapshot already held (for what is not part of the list, like a notice).</summary>
    /// <param name="change">What changed.</param>
    protected virtual void Handled(T change)
    {
    }

    /// <summary>Applies <paramref name="change"/> (a new filter) and sends a complete snapshot, with no delta in between.</summary>
    /// <param name="reason">Tells the client to drop its state first (<see cref="ILiveSink.Resync"/>); <see langword="null"/> to replace it without.</param>
    /// <param name="change">What to change first; <see langword="null"/> for nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    protected async ValueTask RestartAsync(string? reason, Action? change, CancellationToken ct) =>
        await InTurnAsync(
            () =>
            {
                change?.Invoke();
                return SnapshotAsync(reason, ct);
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

    private async Task PumpAsync(LiveListener<LiveChange<T>> listener, CancellationToken ct)
    {
        try
        {
            while (await listener.Changes.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (listener.Changes.TryRead(out var change))
                {
                    await InTurnAsync(() => HandleAsync(change, ct), ct).ConfigureAwait(false);
                }

                if (listener.Overflowed)
                {
                    await InTurnAsync(() => HealAsync(ct), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
    }

    private async Task HandleAsync(LiveChange<T> change, CancellationToken ct)
    {
        try
        {
            if (change.Sequence > _position && !_incomplete)
            {
                await DeliverAsync(change.Sequence, change.Value, ct).ConfigureAwait(false);
            }

            Handled(change.Value);
        }
#pragma warning disable CA1031 // One change that cannot be delivered must not stop the ones after it: a snapshot replaces it.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            feed.Failed(sink.SubscriptionId, ex);
            _incomplete = true;
        }

        if (_incomplete)
        {
            await HealAsync(ct).ConfigureAwait(false);
        }

        Interlocked.Exchange(ref _position, Math.Max(_position, change.Sequence));
    }

    /// <summary>A change was lost on this side: a fresh snapshot, tried again with the next change when the data cannot be read.</summary>
    private async Task HealAsync(CancellationToken ct)
    {
        try
        {
            await SnapshotAsync("sequenceGap", ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // As above: the subscription lives on and tries again with the next change.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            feed.Failed(sink.SubscriptionId, ex);
        }
    }
}

/// <summary>Several items that changed under one sequence, sent as one delta (spec API §8.4).</summary>
/// <param name="Items">The items.</param>
public sealed record LiveDeltaBatch(IReadOnlyList<object> Items) : ILiveDeltaBatch;
