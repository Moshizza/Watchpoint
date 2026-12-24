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

    /// <summary>Finishes what waits, when the node stops.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes once it is finished or given up.</returns>
    Task StopAsync(CancellationToken ct) => Task.CompletedTask;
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
/// last are kept as <see cref="HealthStatus.Unknown"/>. The transitions of the site-wide and the roaming items go to the
/// <see cref="SiteHealthReporter"/> instead of the sinks: one node of the cluster raises their events. A failing sink or observer stops neither the others nor the snapshot.
/// </summary>
internal sealed class NodeHealthMonitor(
    HealthNode node,
    IEnumerable<IHealthCollector> collectors,
    ThresholdEvaluator evaluator,
    IHealthSnapshotChannel channel,
    IEnumerable<IHealthTransitionSink> sinks,
    IEnumerable<IHealthSnapshotObserver> observers,
    ILogger<NodeHealthMonitor> logger,
    SiteHealthReporter? site = null) : IDisposable
{
    /// <summary>How often the snapshot is taken.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly IHealthCollector[] _collectors = [.. collectors];
    private readonly IHealthTransitionSink[] _sinks = [.. sinks];
    private readonly IHealthSnapshotObserver[] _observers = [.. observers];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<HealthItem> _last = [];
    private HashSet<string> _lastRoaming = [];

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
            var siteItems = new HashSet<string>(StringComparer.Ordinal);
            var roamingItems = new HashSet<string>(StringComparer.Ordinal);
            foreach (var collector in _collectors)
            {
                try
                {
                    var collected = await collector.CollectAsync(at, ct).ConfigureAwait(false);
                    readings.AddRange(collected);
                    if (site is not null)
                    {
                        siteItems.UnionWith(collected.Where(r => (r.Scope ?? collector.Scope) == HealthScope.Site).Select(r => r.ItemId));
                        roamingItems.UnionWith(collected.Where(r => (r.Scope ?? collector.Scope) == HealthScope.Roaming).Select(r => r.ItemId));
                    }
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
            var unknown = _last.Where(i => failedCategories.Contains(i.Category) && !measured.Contains(i.Id)).Select(i => i with { Status = HealthStatus.Unknown, At = at }).ToList();
            roamingItems.UnionWith(unknown.Select(i => i.Id).Where(_lastRoaming.Contains));
            _lastRoaming = roamingItems;
            var snapshot = new NodeHealthSnapshot(node, at, [.. items, .. unknown]);
            _last = snapshot.Items;
            Latest = snapshot;

            Log(transitions);

            // The snapshot leaves before the events: another node that takes over knows the events this one is about to publish.
            try
            {
                var roaming = Roaming(roamingItems, at);
                var report = site?.Update(siteItems, [.. transitions.Where(t => siteItems.Contains(t.ItemId))], roaming, at);
                await channel.PublishAsync(snapshot with { SiteReport = report, Roaming = roaming }, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                HealthLog.PublishFailed(logger, e);
            }

            IReadOnlyList<HealthTransition> own = [.. transitions.Where(t => !siteItems.Contains(t.ItemId) && !roamingItems.Contains(t.ItemId))];
            foreach (var sink in _sinks)
            {
                try
                {
                    await sink.OnTransitionsAsync(own, ct).ConfigureAwait(false);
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

            site?.Publish();

            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Lets the sinks and the site reporter finish what waits, when the node stops.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes once they are done.</returns>
    public Task StopAsync(CancellationToken ct) => Task.WhenAll([.. _sinks.Select(s => s.StopAsync(ct)), site?.StopAsync(ct) ?? Task.CompletedTask]);

    public void Dispose() => _gate.Dispose();

    /// <summary>The statuses of the roaming items on this node; one without a decided status is listed as unknown.</summary>
    private List<RoamingHealthLevel> Roaming(HashSet<string> items, DateTimeOffset at)
    {
        var levels = evaluator.Levels(items, at);
        var undecided = items.Except(levels.Select(l => l.ItemId), StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return
        [
            .. levels.Select(l => new RoamingHealthLevel(l.ItemId, l.Metric, l.Status, l.Value, l.Threshold, l.Unit)),
            .. undecided.Select(i => new RoamingHealthLevel(i, ThresholdEvaluator.StateMetric, HealthStatus.Unknown, 0, null, null)),
        ];
    }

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
