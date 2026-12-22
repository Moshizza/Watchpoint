using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Watchpoint.Notifications.Internal;

/// <summary>The metrics of spec NOT §14 (meter <c>Watchpoint.Notifications</c>).</summary>
internal sealed class NotificationsMetrics : IDisposable
{
    public const string MeterName = "Watchpoint.Notifications";

    private readonly Meter _meter;
    private readonly Counter<long> _messages;
    private readonly Counter<long> _missing;
    private readonly Histogram<double> _latency;
    private readonly ConcurrentDictionary<string, long> _depth = new(StringComparer.Ordinal);

    public NotificationsMetrics(IMeterFactory? factory = null)
    {
        _meter = factory?.Create(MeterName) ?? new Meter(MeterName);
        _messages = _meter.CreateCounter<long>("watchpoint.notifications.messages", "{messages}", "Messages by channel and outcome");
        _missing = _meter.CreateCounter<long>("watchpoint.notifications.template.missing_values", "{values}", "Placeholders rendered empty");
        _latency = _meter.CreateHistogram<double>("watchpoint.notifications.latency", "ms", "From request to sent");
        _meter.CreateObservableGauge("watchpoint.notifications.queue.depth",
            () => _depth.Select(d => new Measurement<long>(d.Value, new KeyValuePair<string, object?>("channel", d.Key))), "{messages}", "Queued messages per channel instance");
    }

    public void Outcome(string channel, string outcome) =>
        _messages.Add(1, new KeyValuePair<string, object?>("channel", channel), new KeyValuePair<string, object?>("outcome", outcome));

    public void MissingValues(int count) => _missing.Add(count);

    public void Latency(string channel, TimeSpan elapsed) => _latency.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("channel", channel));

    public void QueueDepth(string channel, long depth) => _depth[channel] = depth;

    public void Dispose() => _meter.Dispose();
}
