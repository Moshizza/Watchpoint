using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Watchpoint.Api.Internal.Live;

/// <summary>Metrics of the live hub (meter <c>Watchpoint.Api</c>, spec API §10).</summary>
internal sealed class LiveMetrics : IDisposable
{
    private readonly Meter _meter;
    private readonly ConcurrentDictionary<string, int> _connections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _subscriptions = new(StringComparer.Ordinal);

    public LiveMetrics(IMeterFactory factory)
    {
        _meter = factory.Create(ApiMetricsNames.Meter);
        Messages = _meter.CreateCounter<long>("watchpoint.api.live.messages", description: "Live messages sent by topic and kind");
        Queue = _meter.CreateHistogram<int>("watchpoint.api.live.queue", description: "Length of the outbound queue");
        Resyncs = _meter.CreateCounter<long>("watchpoint.api.live.resyncs", description: "Resyncs by reason");
        _meter.CreateObservableGauge("watchpoint.api.live.connections", () => Measure(_connections, "clientKind"), description: "Open live connections");
        _meter.CreateObservableGauge("watchpoint.api.live.subscriptions", () => Measure(_subscriptions, "topic"), description: "Active live subscriptions");
    }

    public Counter<long> Messages { get; }

    public Histogram<int> Queue { get; }

    public Counter<long> Resyncs { get; }

    public void Connection(string clientKind, int delta) => _connections.AddOrUpdate(clientKind, delta, (_, v) => v + delta);

    public void Subscription(string topic, int delta) => _subscriptions.AddOrUpdate(topic, delta, (_, v) => v + delta);

    public void Dispose() => _meter.Dispose();

    private static IEnumerable<Measurement<int>> Measure(ConcurrentDictionary<string, int> values, string tag) =>
        values.Select(kv => new Measurement<int>(kv.Value, new KeyValuePair<string, object?>(tag, kv.Key)));
}

internal static class ApiMetricsNames
{
    public const string Meter = "Watchpoint.Api";
}
