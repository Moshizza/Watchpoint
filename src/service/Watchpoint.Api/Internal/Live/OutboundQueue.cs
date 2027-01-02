using Watchpoint.Api.Contracts.Live;

namespace Watchpoint.Api.Internal.Live;

internal enum OutKind
{
    Snapshot,
    Delta,
    Resync,
    Notice,
    Closing,
}

/// <summary>A message waiting to be sent; deltas keep their item until the send loop serialises it, so they can still be merged.</summary>
internal sealed class OutMessage
{
    public required OutKind Kind { get; init; }

    public string? SubscriptionId { get; init; }

    public bool Coalescable { get; init; }

    public long Sequence { get; set; }

    public object? Item { get; set; }

    public string? Key { get; init; }

    public ReadOnlyMemory<byte> Bytes { get; init; }

    public int Chunk { get; init; }

    public int ChunkCount { get; init; }

    public string? Reason { get; init; }

    public NoticeMessage? Notice { get; init; }

    public LinkedListNode<OutMessage>? Node { get; set; }
}

/// <summary>What an enqueue did to the queue limits.</summary>
/// <param name="Overflowed">Coalescable subscriptions whose pending messages were dropped: each needs <c>ResyncAsync("overflow")</c>,
/// and nothing of it is queued until then.</param>
/// <param name="Overloaded">The non-coalescable messages alone exceed the limit: the connection must close.</param>
internal readonly record struct EnqueueResult(IReadOnlyList<string> Overflowed, bool Overloaded)
{
    public static EnqueueResult None { get; } = new([], false);
}

/// <summary>
/// The ordered outbound queue of one connection (spec API §8.6). Deltas of coalescable subscriptions with the same key are
/// merged and move to the tail (so sequences stay in order); the dequeue side holds the message rate at
/// <c>MessagesPerSecond</c>; above <c>OutboundQueueMax</c> pending messages coalescable subscriptions are dropped for a resync.
/// What such a subscription sends before that resync is dropped too: it would take the position of the client past the
/// messages it never got, and a reconnect would resume from there.
/// </summary>
internal sealed class OutboundQueue(int max, int messagesPerSecond, TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly LinkedList<OutMessage> _list = [];
    private readonly Dictionary<(string Subscription, string Key), OutMessage> _keyed = [];

    /// <summary>The subscriptions whose messages were dropped and whose resync is not queued yet.</summary>
    private readonly HashSet<string> _awaitingResync = new(StringComparer.Ordinal);
    private TaskCompletionSource _available = NewSignal();
    private readonly TaskCompletionSource _closingSignal = NewSignal();
    private OutMessage? _closing;
    private bool _completed;
    private long _windowStart = time.GetTimestamp();
    private int _sentInWindow;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _list.Count;
            }
        }
    }

    public EnqueueResult EnqueueSnapshot(string subscriptionId, bool coalescable, long sequence, IReadOnlyList<ReadOnlyMemory<byte>> chunks)
    {
        lock (_lock)
        {
            if (_awaitingResync.Contains(subscriptionId))
            {
                return EnqueueResult.None;
            }

            for (var i = 0; i < chunks.Count; i++)
            {
                Add(new OutMessage { Kind = OutKind.Snapshot, SubscriptionId = subscriptionId, Coalescable = coalescable, Sequence = sequence, Bytes = chunks[i], Chunk = i, ChunkCount = chunks.Count });
            }

            return CheckLimits();
        }
    }

    public EnqueueResult EnqueueDelta(string subscriptionId, bool coalescable, long sequence, object item, string? key)
    {
        lock (_lock)
        {
            if (_awaitingResync.Contains(subscriptionId))
            {
                return EnqueueResult.None;
            }

            if (coalescable && key is not null && _keyed.TryGetValue((subscriptionId, key), out var pending))
            {
                item = pending.Item is ILiveDeltaItem older && older.GetType() == item.GetType() ? older.Merge(item) : item;
                _list.Remove(pending.Node!);
                _keyed.Remove((subscriptionId, key));
            }

            var message = new OutMessage { Kind = OutKind.Delta, SubscriptionId = subscriptionId, Coalescable = coalescable, Sequence = sequence, Item = item, Key = key };
            Add(message);
            if (coalescable && key is not null)
            {
                _keyed[(subscriptionId, key)] = message;
            }

            return CheckLimits();
        }
    }

    /// <summary>Drops the pending messages of the subscription and queues the resync.</summary>
    public void EnqueueResync(string subscriptionId, string reason)
    {
        lock (_lock)
        {
            Drop(subscriptionId);
            _awaitingResync.Remove(subscriptionId);
            Add(new OutMessage { Kind = OutKind.Resync, SubscriptionId = subscriptionId, Reason = reason });
        }
    }

    /// <summary>Whether messages of the subscription were dropped and its resync is still to come.</summary>
    /// <param name="subscriptionId">The subscription.</param>
    public bool AwaitsResync(string subscriptionId)
    {
        lock (_lock)
        {
            return _awaitingResync.Contains(subscriptionId);
        }
    }

    public void EnqueueNotice(NoticeMessage notice)
    {
        lock (_lock)
        {
            Add(new OutMessage { Kind = OutKind.Notice, Notice = notice });
        }
    }

    /// <summary>Queues the closing message ahead of everything else (the rest is dropped once it is sent).</summary>
    public void EnqueueClosing(string reason)
    {
        lock (_lock)
        {
            _closing ??= new OutMessage { Kind = OutKind.Closing, Reason = reason };
            Signal();
            _closingSignal.TrySetResult();
        }
    }

    /// <summary>Drops the pending messages of one subscription (it was removed).</summary>
    public void Remove(string subscriptionId)
    {
        lock (_lock)
        {
            Drop(subscriptionId);
            _awaitingResync.Remove(subscriptionId);
        }
    }

    /// <summary>Waits for the next message to send, honouring the message rate; <see langword="null"/> after the closing message.</summary>
    public async ValueTask<OutMessage?> DequeueAsync(CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            TimeSpan delay = default;
            lock (_lock)
            {
                if (_completed)
                {
                    return null;
                }

                if (_closing is { } closing)
                {
                    _completed = true;
                    _closing = null;
                    return closing;
                }

                if (_list.Count > 0)
                {
                    var elapsed = time.GetElapsedTime(_windowStart);
                    if (elapsed >= TimeSpan.FromSeconds(1))
                    {
                        _windowStart = time.GetTimestamp();
                        _sentInWindow = 0;
                        elapsed = TimeSpan.Zero;
                    }

                    if (_sentInWindow < messagesPerSecond)
                    {
                        _sentInWindow++;
                        var first = _list.First!.Value;
                        _list.RemoveFirst();
                        if (first.Key is not null && first.Coalescable)
                        {
                            _keyed.Remove((first.SubscriptionId!, first.Key));
                        }

                        return first;
                    }

                    delay = TimeSpan.FromSeconds(1) - elapsed;
                    wait = _available.Task;
                }
                else
                {
                    wait = _available.Task;
                }
            }

            if (delay > TimeSpan.Zero)
            {
                // Rate limit reached: the queue keeps accepting (and coalescing) while the send loop sleeps; a closing message wakes it.
                await Task.WhenAny(Task.Delay(delay, time, ct), _closingSignal.Task).ConfigureAwait(false);
            }
            else
            {
                await wait.WaitAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Add(OutMessage message)
    {
        message.Node = _list.AddLast(message);
        Signal();
    }

    private void Signal()
    {
        var signal = _available;
        _available = NewSignal();
        signal.TrySetResult();
    }

    private void Drop(string subscriptionId)
    {
        for (var node = _list.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.SubscriptionId == subscriptionId)
            {
                if (node.Value.Key is not null)
                {
                    _keyed.Remove((subscriptionId, node.Value.Key));
                }

                _list.Remove(node);
            }

            node = next;
        }
    }

    private EnqueueResult CheckLimits()
    {
        if (_list.Count <= max)
        {
            return EnqueueResult.None;
        }

        var overflowed = _list.Where(m => m.Coalescable && m.SubscriptionId is not null).Select(m => m.SubscriptionId!).Distinct(StringComparer.Ordinal).ToList();
        foreach (var id in overflowed)
        {
            Drop(id);
            _awaitingResync.Add(id);
        }

        return new EnqueueResult(overflowed, _list.Count > max);
    }
}
