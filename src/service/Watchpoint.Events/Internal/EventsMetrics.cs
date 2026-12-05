using System.Diagnostics.Metrics;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>Metrics of the events module (spec EVT §10).</summary>
internal sealed class EventsMetrics : IDisposable
{
    private readonly Meter _meter = new("Watchpoint.Events");
    private readonly Counter<long> _recorded;
    private int _subscriptions;

    public EventsMetrics()
    {
        _recorded = _meter.CreateCounter<long>("watchpoint.events.recorded");
        _meter.CreateObservableGauge("watchpoint.events.live.subscriptions", () => Volatile.Read(ref _subscriptions));
    }

    public void Recorded(string category, Severity severity) =>
        _recorded.Add(1, new KeyValuePair<string, object?>("category", category), new KeyValuePair<string, object?>("severity", severity.ToString()));

    public void SubscriptionOpened() => Interlocked.Increment(ref _subscriptions);

    public void SubscriptionClosed() => Interlocked.Decrement(ref _subscriptions);

    public void Dispose() => _meter.Dispose();
}
