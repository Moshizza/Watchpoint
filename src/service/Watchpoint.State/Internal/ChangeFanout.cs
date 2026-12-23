using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// Non-blocking fan-out of state changes to registered listeners (spec STA §6.5). A listener's queue is bounded;
/// when full the change is discarded for that listener and it is marked <see cref="IStateChangeListener.Overflowed"/>
/// instead of slowing down or dropping older changes for everyone else — the writer (a partition worker) never
/// waits on a listener.
/// </summary>
internal sealed class ChangeFanout(RecentChangesRing ring, ILogger<ChangeFanout> logger) : IStateChangeFeed
{
    private readonly ConcurrentDictionary<Listener, bool> _listeners = new();

    /// <summary>The changes waiting for delivery before a worker waits its turn to deliver instead of leaving them to another.</summary>
    private const int MaxPending = 10_000;

    /// <summary>
    /// Makes numbering a change and queueing it for delivery one step across the partition workers. Nothing else happens
    /// under it, whatever the number of listeners.
    /// </summary>
    private readonly Lock _order = new();

    /// <summary>Held by the one worker that delivers; the others leave their change in <see cref="_pending"/>.</summary>
    private readonly Lock _delivery = new();

    /// <summary>The numbered changes not yet offered to the listeners, in sequence order.</summary>
    private readonly ConcurrentQueue<StateChange> _pending = new();

    /// <inheritdoc />
    public IStateChangeListener Subscribe(string name, int capacity)
    {
        var listener = new Listener(name, capacity, Remove);

        // Under the order lock: every change numbered before the registration is complete in the ring, every later one
        // reaches the listener, so a resume from the ring (GetChangesSince) misses none. A change numbered just before
        // may reach it as well: a subscription skips what its position already covers.
        lock (_order)
        {
            _listeners.TryAdd(listener, true);
        }

        return listener;
    }

    /// <inheritdoc />
    public IReadOnlyList<StateChange>? GetChangesSince(long sequence, int max) => ring.GetSince(sequence, max);

    /// <inheritdoc />
    public long LastSequence => ring.LastSequence;

    /// <summary>
    /// Numbers a change (<see cref="RecentChangesRing.Append"/>) and delivers it to every registered listener, in
    /// sequence order whichever partition worker produced it; never blocks on a listener. A client ignores a delta at or
    /// below the last sequence it applied (API §8.4), so a change overtaken by a later one would never be shown.
    /// </summary>
    /// <param name="entityId">The entity that changed.</param>
    /// <param name="changedProperties">The properties that changed.</param>
    /// <param name="healthChanged">Whether the health or the availability of the server changed.</param>
    /// <param name="newOverallState">The new overall state when it changed.</param>
    /// <param name="at">When the change was applied.</param>
    /// <param name="floor">The event log sequence of the record that produced the change, or 0.</param>
    public void Append(Guid entityId, IReadOnlyList<PropertyPath> changedProperties, bool healthChanged, OverallState? newOverallState, DateTimeOffset at, long floor = 0)
    {
        lock (_order)
        {
            _pending.Enqueue(ring.Append(entityId, changedProperties, healthChanged, newOverallState, at, floor));
        }

        Deliver();
    }

    /// <summary>
    /// Offers the pending changes to every listener, one worker at a time and so in order. A worker that finds another one
    /// delivering leaves its change to it, and only waits when too many are pending (the producers outrun the delivery).
    /// </summary>
    private void Deliver()
    {
        // Checked again after each round: a change queued while the deliverer was leaving is not left behind.
        while (!_pending.IsEmpty)
        {
            if (_pending.Count > MaxPending)
            {
                _delivery.Enter();
            }
            else if (!_delivery.TryEnter())
            {
                return;
            }

            try
            {
                while (_pending.TryDequeue(out var change))
                {
                    foreach (var (listener, _) in _listeners)
                    {
                        if (listener.Offer(change))
                        {
                            StateLog.ListenerOverflowed(logger, listener.Name);
                        }
                    }
                }
            }
            finally
            {
                _delivery.Exit();
            }
        }
    }

    private void Remove(Listener listener) => _listeners.TryRemove(listener, out _);

    private sealed class Listener(string name, int capacity, Action<Listener> onDispose) : IStateChangeListener
    {
        private readonly Channel<StateChange> _channel = Channel.CreateBounded<StateChange>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = false });
        private int _overflowed;

        public string Name { get; } = name;

        public ChannelReader<StateChange> Changes => _channel.Reader;

        public bool Overflowed => Interlocked.Exchange(ref _overflowed, 0) == 1;

        /// <summary>Tries to deliver a change; returns <see langword="true"/> the first time the queue was found full.</summary>
        public bool Offer(StateChange change)
        {
            if (_channel.Writer.TryWrite(change))
            {
                return false;
            }

            return Interlocked.Exchange(ref _overflowed, 1) == 0;
        }

        public void Dispose()
        {
            _channel.Writer.TryComplete();
            onDispose(this);
        }
    }
}
