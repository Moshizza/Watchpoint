using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Watchpoint.Scripting;

/// <summary>The metrics of scripting (SCR §13), meter <c>Watchpoint.Scripting</c>.</summary>
internal sealed class ScriptingMetrics : IDisposable
{
    public const string MeterName = "Watchpoint.Scripting";
    private readonly Meter _meter;
    private readonly Counter<long> _invocations;
    private readonly Counter<long> _dropped;
    private readonly Histogram<double> _duration;
    private readonly ConcurrentDictionary<string, (long Queue, long Heap)> _scripts = new(StringComparer.Ordinal);

    public ScriptingMetrics(IMeterFactory? factory = null)
    {
        _meter = factory?.Create(MeterName) ?? new Meter(MeterName);
        _invocations = _meter.CreateCounter<long>("watchpoint.scripts.invocations", "{invocations}", "Script handler invocations");
        _dropped = _meter.CreateCounter<long>("watchpoint.scripts.events.dropped", "{events}", "Events that did not start a script because of a limit");
        _duration = _meter.CreateHistogram<double>("watchpoint.scripts.duration", "ms", "Duration of script handler invocations");
        _meter.CreateObservableGauge("watchpoint.scripts.queue.depth", () => _scripts.Select(s => new Measurement<long>(s.Value.Queue, new KeyValuePair<string, object?>("script", s.Key))), "{invocations}");
        _meter.CreateObservableGauge("watchpoint.scripts.heap.bytes", () => _scripts.Select(s => new Measurement<long>(s.Value.Heap, new KeyValuePair<string, object?>("script", s.Key))), "By");
    }

    public void Invocation(string script, string outcome, double durationMs)
    {
        var tags = new KeyValuePair<string, object?>[] { new("script", script), new("outcome", outcome) };
        _invocations.Add(1, tags);
        _duration.Record(durationMs, new KeyValuePair<string, object?>("script", script));
    }

    public void Dropped(string script, string reason) => _dropped.Add(1, new KeyValuePair<string, object?>("script", script), new KeyValuePair<string, object?>("reason", reason));

    public void Status(string script, long queueDepth, long heapBytes) => _scripts[script] = (queueDepth, heapBytes);

    public void Forget(string script) => _scripts.TryRemove(script, out _);

    public void Dispose() => _meter.Dispose();
}
