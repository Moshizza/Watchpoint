using System.Diagnostics;
using System.Diagnostics.Metrics;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.Log;

namespace Watchpoint.Pipeline.Internal;

/// <summary>Metrics and traces of the event log (spec PIP §12): meter and activity source <c>Watchpoint.Pipeline</c>.</summary>
internal sealed class PipelineMetrics : IDisposable
{
    public const string MeterName = "Watchpoint.Pipeline";

    private readonly Meter _meter;
    private readonly Counter<long> _records;
    private readonly Histogram<double> _appendDuration;
    private readonly Counter<long> _outboxRetries;
    private int _outboxPending;
    private readonly Counter<long> _observations;
    private readonly Histogram<double> _ingestLatency;
    private readonly Histogram<double> _subscriberDuration;
    private readonly Counter<long> _subscriberErrors;
    private readonly Counter<long> _sideEffectsFailed;
    private Func<IEnumerable<Measurement<int>>>? _partitionQueues;
    private const int LatencySamples = 2048;
    private static readonly TimeSpan _latencyWindow = TimeSpan.FromMinutes(1);
    private readonly TimeProvider _time;
    private readonly long[] _latencyAt = new long[LatencySamples];
    private readonly double[] _latencies = new double[LatencySamples];
    private long _latencyCount;
    private long _observationCount;
    private long _coalescedCount;
    private Func<IEnumerable<Measurement<int>>>? _sideEffectQueues;

    public PipelineMetrics(IMeterFactory? meterFactory = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        Writes = new LogWriteStatus(_time);
        _meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        _records = _meter.CreateCounter<long>("watchpoint.pipeline.records", "{records}", "Records appended to the event log.");
        _appendDuration = _meter.CreateHistogram<double>("watchpoint.pipeline.append.duration", "ms", "Duration of an append call until all records are acknowledged.");
        _outboxRetries = _meter.CreateCounter<long>("watchpoint.pipeline.outbox.retries", "{attempts}", "Failed attempts to append a registry outbox record to the log.");
        _meter.CreateObservableGauge("watchpoint.pipeline.outbox.pending", () => Volatile.Read(ref _outboxPending), "{records}", "Registry outbox records waiting to be published, as last seen by the publisher.");
        _observations = _meter.CreateCounter<long>("watchpoint.pipeline.observations", "{observations}", "Observations ingested, by outcome.");
        _ingestLatency = _meter.CreateHistogram<double>("watchpoint.pipeline.ingest.latency", "ms", "Time from reception of an observation until the subscribers are done.");
        _subscriberDuration = _meter.CreateHistogram<double>("watchpoint.pipeline.subscriber.duration", "ms", "Duration of one subscriber call.");
        _subscriberErrors = _meter.CreateCounter<long>("watchpoint.pipeline.subscriber.errors", "{errors}", "Subscriber calls that threw.");
        _sideEffectsFailed = _meter.CreateCounter<long>("watchpoint.pipeline.sideeffects.failed", "{effects}", "Side effects that failed on their last attempt.");
        _meter.CreateObservableGauge("watchpoint.pipeline.partition.queue", () => _partitionQueues?.Invoke() ?? [], "{items}", "Observations waiting per partition.");
        _meter.CreateObservableGauge("watchpoint.pipeline.sideeffects.queue", () => _sideEffectQueues?.Invoke() ?? [], "{items}", "Side effects waiting per class.");
    }

    /// <summary>What the log takes from this node.</summary>
    public LogWriteStatus Writes { get; }

    /// <summary>The activity source used when records are processed by consumers.</summary>
    public static ActivitySource ActivitySource { get; } = new(MeterName);

    public void RecordAppended(string kind) => _records.Add(1, new KeyValuePair<string, object?>("kind", kind));

    public void AppendCompleted(TimeSpan duration) => _appendDuration.Record(duration.TotalMilliseconds);

    public void OutboxPending(int count) => Volatile.Write(ref _outboxPending, count);

    public void OutboxRetried() => _outboxRetries.Add(1);

    public void Observation(string connection, IngestOutcome outcome, string? code = null)
    {
        var name = outcome switch
        {
            IngestOutcome.Accepted => "accepted",
            IngestOutcome.Unchanged => "unchanged",
            IngestOutcome.Coalesced => "coalesced",
            IngestOutcome.Rejected => "rejected",
            _ => "disabled",
        };
        Interlocked.Increment(ref _observationCount);
        if (outcome == IngestOutcome.Coalesced)
        {
            Interlocked.Increment(ref _coalescedCount);
        }

        if (code == PipelineErrors.LogUnavailableCode)
        {
            Writes.NotRecorded();
        }

        if (code is null)
        {
            _observations.Add(1, new KeyValuePair<string, object?>("connection", connection), new KeyValuePair<string, object?>("outcome", name));
        }
        else
        {
            _observations.Add(
                1,
                new KeyValuePair<string, object?>("connection", connection),
                new KeyValuePair<string, object?>("outcome", name),
                new KeyValuePair<string, object?>("code", code));
        }
    }

    public void IngestCompleted(TimeSpan latency)
    {
        _ingestLatency.Record(latency.TotalMilliseconds);
        var slot = (int)((Interlocked.Increment(ref _latencyCount) - 1) % LatencySamples);
        _latencies[slot] = latency.TotalMilliseconds;
        Volatile.Write(ref _latencyAt[slot], _time.GetTimestamp());
    }

    /// <summary>Observations settled since the node started.</summary>
    public long ObservationCount => Interlocked.Read(ref _observationCount);

    /// <summary>Observations coalesced since the node started.</summary>
    public long CoalescedCount => Interlocked.Read(ref _coalescedCount);

    /// <summary>The 95th percentile latency of the newest observations of the last minute, 0 without any.</summary>
    public double RecentLatencyP95Ms()
    {
        var now = _time.GetTimestamp();
        var filled = (int)Math.Min(Interlocked.Read(ref _latencyCount), LatencySamples);
        var recent = new List<double>(filled);
        for (var i = 0; i < filled; i++)
        {
            if (_time.GetElapsedTime(Volatile.Read(ref _latencyAt[i]), now) <= _latencyWindow)
            {
                recent.Add(_latencies[i]);
            }
        }

        if (recent.Count == 0)
        {
            return 0;
        }

        recent.Sort();
        return recent[(int)Math.Ceiling(recent.Count * 0.95) - 1];
    }

    public void SubscriberCalled(string subscriber, TimeSpan duration) =>
        _subscriberDuration.Record(duration.TotalMilliseconds, new KeyValuePair<string, object?>("subscriber", subscriber));

    public void SubscriberFailed(string subscriber) => _subscriberErrors.Add(1, new KeyValuePair<string, object?>("subscriber", subscriber));

    public void SideEffectFailed(SideEffectClass effectClass, string kind) =>
        _sideEffectsFailed.Add(1, new KeyValuePair<string, object?>("class", effectClass.ToString()), new KeyValuePair<string, object?>("kind", kind));

    public void ObservePartitionQueues(Func<IEnumerable<Measurement<int>>> read) => _partitionQueues = read;

    public void ObserveSideEffectQueues(Func<IEnumerable<Measurement<int>>> read) => _sideEffectQueues = read;

    public void Dispose() => _meter.Dispose();
}
