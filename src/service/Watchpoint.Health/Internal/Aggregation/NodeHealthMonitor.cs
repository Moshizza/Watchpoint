using System.Globalization;
using Microsoft.Extensions.Logging;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Thresholds;

namespace Watchpoint.Health.Internal.Aggregation;

/// <summary>Receives the status transitions of this node's items (system events, history).</summary>
internal interface IHealthTransitionSink
{
    /// <summary>Handles the transitions of one snapshot; called for every snapshot, also without transitions.</summary>
    /// <param name="transitions">The transitions, in item order.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes once they are handled.</returns>
    ValueTask OnTransitionsAsync(IReadOnlyList<HealthTransition> transitions, CancellationToken ct);
}

/// <summary>Receives every node snapshot this node takes (the 5-minute history).</summary>
internal interface IHealthSnapshotObserver
{
    /// <summary>Observes a snapshot.</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes once it is handled.</returns>
    ValueTask OnSnapshotAsync(NodeHealthSnapshot snapshot, CancellationToken ct);
}

/// <summary>
/// Takes this node's snapshot (spec HLT §6): runs every collector, applies the thresholds, publishes the snapshot on the
/// channel and hands the transitions to the sinks. A failing collector does not stop the others: the items it reported
/// last are kept as <see cref="HealthStatus.Unknown"/>. A failing sink or observer stops neither the others nor the snapshot.
/// </summary>
internal sealed class NodeHealthMonitor(
    HealthNode node,
    IEnumerable<IHealthCollector> collectors,
    ThresholdEvaluator evaluator,
    IHealthSnapshotChannel channel,
    IEnumerable<IHealthTransitionSink> sinks,
    IEnumerable<IHealthSnapshotObserver> observers,
    ILogger<NodeHealthMonitor> logger) : IDisposable
{
    /// <summary>How often the snapshot is taken.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly IHealthCollector[] _collectors = [.. collectors];
    private readonly IHealthTransitionSink[] _sinks = [.. sinks];
    private readonly IHealthSnapshotObserver[] _observers = [.. observers];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<HealthItem> _last = [];

    /// <summary>Gets the latest snapshot this node took, or null before the first.</summary>
    public NodeHealthSnapshot? Latest { get; private set; }

    /// <summary>Takes, publishes and returns a snapshot.</summary>
    /// <param name="at">The snapshot time.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The snapshot.</returns>
    public async Task<NodeHealthSnapshot> RunOnceAsync(DateTimeOffset at, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var readings = new List<HealthReading>();
            var failed = new List<string>();
            foreach (var collector in _collectors)
            {
                try
                {
                    readings.AddRange(await collector.CollectAsync(at, ct).ConfigureAwait(false));
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    HealthLog.CollectorFailed(logger, collector.Name, e);
                    failed.Add(collector.Name);
                }
            }

            var (items, transitions) = evaluator.Evaluate(readings, at);
            var failedCategories = _collectors.Where(c => failed.Contains(c.Name)).Select(c => c.Category).ToHashSet(StringComparer.Ordinal);
            var measured = items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            var unknown = _last.Where(i => failedCategories.Contains(i.Category) && !measured.Contains(i.Id)).Select(i => i with { Status = HealthStatus.Unknown, At = at });
            var snapshot = new NodeHealthSnapshot(node, at, [.. items, .. unknown]);
            _last = snapshot.Items;
            Latest = snapshot;

            Log(transitions);
            foreach (var sink in _sinks)
            {
                try
                {
                    await sink.OnTransitionsAsync(transitions, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    HealthLog.ReceiverFailed(logger, sink.GetType().Name, e);
                }
            }

            foreach (var observer in _observers)
            {
                try
                {
                    await observer.OnSnapshotAsync(snapshot, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    HealthLog.ReceiverFailed(logger, observer.GetType().Name, e);
                }
            }

            try
            {
                await channel.PublishAsync(snapshot, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                HealthLog.PublishFailed(logger, e);
            }

            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private void Log(IReadOnlyList<HealthTransition> transitions)
    {
        foreach (var t in transitions)
        {
            if (t.To == HealthStatus.Ok)
            {
                HealthLog.Recovered(logger, t.ItemId);
            }
            else
            {
                HealthLog.Degraded(logger, t.ItemId, t.To.ToString(), t.Metric, t.Value, t.Unit ?? string.Empty,
                    t.Threshold?.ToString(CultureInfo.InvariantCulture) ?? "none");
            }
        }
    }
}
