using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Watchpoint.Api.Contracts.Live;

/// <summary>
/// Numbers changes and delivers them to every listener in that order, whichever thread produced them (spec API §8.4,
/// STA §6.5). A client ignores a delta at or below the last sequence it applied, so a change overtaken by a later one would
/// be lost: numbering and queueing are one step under one short lock, and one thread at a time delivers, outside that lock.
/// The producer never waits for a listener: a full listener loses the change and is marked <see cref="LiveListener{T}.Overflowed"/>.
/// </summary>
/// <typeparam name="T">The change, with its sequence.</typeparam>
/// <param name="onOverflow">Called with the name of a listener when its queue was found full; <see langword="null"/> for none.</param>
public sealed class LiveFanout<T>(Action<string>? onOverflow = null)
{
    private readonly ConcurrentDictionary<LiveListener<T>, bool> _listeners = new();

    /// <summary>The changes waiting for delivery before a producer waits its turn to deliver instead of leaving them to another.</summary>
    private const int MaxPending = 10_000;

    /// <summary>
    /// Makes numbering a change and queueing it for delivery one step across the producers. Nothing else happens under it,
    /// whatever the number of listeners.
    /// </summary>
    private readonly Lock _order = new();

    /// <summary>Held by the one producer that delivers; the others leave their change in <see cref="_pending"/>.</summary>
    private readonly Lock _delivery = new();

    /// <summary>The numbered changes not yet offered to the listeners, in sequence order.</summary>
    private readonly ConcurrentQueue<T> _pending = new();

    /// <summary>Gets the number of listeners.</summary>
    internal int Listeners => _listeners.Count;

    /// <summary>Registers a listener: it receives every change numbered from now on, and possibly the ones just before.</summary>
    /// <param name="name">The name, for the log.</param>
    /// <param name="capacity">The changes its queue holds.</param>
    /// <returns>The listener; dispose it to stop.</returns>
    public LiveListener<T> Subscribe(string name, int capacity)
    {
        var listener = new LiveListener<T>(name, capacity, l => _listeners.TryRemove(l, out _));
        lock (_order)
        {
            _listeners.TryAdd(listener, true);
        }

        return listener;
    }

    /// <summary>Numbers a change and delivers it to every listener, in the order of the numbers.</summary>
    /// <typeparam name="TState">What <paramref name="number"/> needs.</typeparam>
    /// <param name="state">Passed to <paramref name="number"/>, so that it needs no closure.</param>
    /// <param name="number">Takes the next sequence and returns the change; runs under the lock, so it does nothing else.</param>
    public void Append<TState>(TState state, Func<TState, T> number)
    {
        ArgumentNullException.ThrowIfNull(number);
        lock (_order)
        {
            _pending.Enqueue(number(state));
        }

        Deliver();
    }

    /// <summary>
    /// Offers the pending changes to every listener, one producer at a time and so in order. A producer that finds another one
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
                            onOverflow?.Invoke(listener.Name);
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
}

/// <summary>A listener of a <see cref="LiveFanout{T}"/>: a bounded queue of changes, in sequence order.</summary>
/// <typeparam name="T">The change.</typeparam>
public sealed class LiveListener<T> : IDisposable
{
    private readonly Channel<T> _channel;
    private readonly Action<LiveListener<T>> _onDispose;
    private int _overflowed;

    internal LiveListener(string name, int capacity, Action<LiveListener<T>> onDispose)
    {
        Name = name;
        _onDispose = onDispose;
        _channel = Channel.CreateBounded<T>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = false });
    }

    /// <summary>Gets the name.</summary>
    public string Name { get; }

    /// <summary>Gets the changes.</summary>
    public ChannelReader<T> Changes => _channel.Reader;

    /// <summary>Gets a value indicating whether changes were lost because the queue was full; reading it resets it.</summary>
    public bool Overflowed => Interlocked.Exchange(ref _overflowed, 0) == 1;

    /// <summary>Tries to deliver a change; returns <see langword="true"/> the first time the queue was found full.</summary>
    internal bool Offer(T change) => !_channel.Writer.TryWrite(change) && Interlocked.Exchange(ref _overflowed, 1) == 0;

    /// <inheritdoc />
    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _onDispose(this);
    }
}
