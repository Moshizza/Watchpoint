using Microsoft.Extensions.Logging;

namespace Watchpoint.Api.Contracts.Live;

/// <summary>A change of a <see cref="LiveFeed{T}"/> with its sequence.</summary>
/// <typeparam name="T">What changed.</typeparam>
/// <param name="Sequence">The sequence, greater than that of every earlier change.</param>
/// <param name="Value">What changed.</param>
public readonly record struct LiveChange<T>(long Sequence, T Value);

/// <summary>
/// The changes of one live topic under a per-node sequence (spec API §8.4). The topic publishes every change of its data
/// here, after the data itself changed; its subscriptions derive from <see cref="LiveSubscription{T}"/> and receive the
/// changes in order. Publishing only numbers and queues: no subscriber is called on the producer's thread.
/// </summary>
/// <typeparam name="T">What changed: the item, or only its id when the subscription reads the current state.</typeparam>
/// <param name="topic">The topic name.</param>
/// <param name="logger">The logger of delivery faults; <see langword="null"/> logs nothing.</param>
/// <param name="time">The clock of the back-off; <see langword="null"/> for the system clock.</param>
public sealed class LiveFeed<T>(string topic, ILogger? logger = null, TimeProvider? time = null)
{
    /// <summary>The changes a subscription may be behind before it gets a fresh snapshot instead.</summary>
    internal const int Capacity = 10_000;

    private readonly LiveFanout<LiveChange<T>> _fanout = new();
    private long _sequence;

    internal TimeProvider Time { get; } = time ?? TimeProvider.System;

    /// <summary>Gets the sequence of the last change: the stamp of a snapshot, taken before the data is read.</summary>
    public long LastSequence => Interlocked.Read(ref _sequence);

    /// <summary>Numbers a change and queues it for every subscription; any thread, never waits for a subscriber.</summary>
    /// <param name="value">What changed; the topic's data already holds the change.</param>
    public void Publish(T value) =>
        _fanout.Append((Feed: this, Value: value), static s => new LiveChange<T>(Interlocked.Increment(ref s.Feed._sequence), s.Value));

    /// <summary>Gets the number of subscriptions listening.</summary>
    internal int Listeners => _fanout.Listeners;

    internal LiveListener<LiveChange<T>> Listen() => _fanout.Subscribe("live:" + topic, Capacity);

    internal void Failed(string subscriptionId, Exception exception)
    {
        if (logger is not null)
        {
            ApiLog.LiveDeliveryFailed(logger, subscriptionId, topic, exception);
        }
    }
}
