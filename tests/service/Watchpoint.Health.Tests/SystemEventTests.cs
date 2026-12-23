using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Events;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Health.Internal.Bundle;
using Watchpoint.Health.Internal.Capacity;
using Watchpoint.Health.Internal.History;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Logging;
using Xunit;
using static Watchpoint.Health.Tests.Readings;

namespace Watchpoint.Health.Tests;

public sealed class SystemEventTests : IDisposable
{
    private static readonly HealthNode _node = new(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), "node-a", ["front"]);

    private readonly LogCollector _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _logs.Dispose();

    [Fact]
    public void HLT_U_032_The_health_event_kinds_are_in_the_catalogue_from_its_creation()
    {
        var services = new ServiceCollection();
        services.AddWatchpointEvents(Path.GetTempPath());
        services.AddWatchpointHealth(Path.GetTempPath());
        using var provider = services.BuildServiceProvider();

        // No start-up task ran: a background service may publish before them.
        var catalogue = provider.GetRequiredService<ISystemEventCatalogue>();

        catalogue.All.Where(d => d.Kind.StartsWith("health.", StringComparison.Ordinal)).Select(d => (d.Kind, d.Severity, d.TitleKey)).ShouldBe(
        [
            ("health.error", Severity.Fault, "events.health.error.title"),
            ("health.recovered", Severity.Normal, "events.health.recovered.title"),
            ("health.warning", Severity.Warning, "events.health.warning.title"),
        ]);
    }

    [Fact]
    public async Task HLT_U_033_The_loops_take_no_snapshot_before_the_node_has_started()
    {
        using var db = new SqliteHealthDb();
        var channel = new LocalHealthSnapshotChannel();
        using var aggregator = new ClusterHealthAggregator(channel, () => [_node]);
        var time = TestTime.CreateProvider(T0);
        var store = new HealthHistoryStore(db);
        var advisor = new CapacityAdvisor(store, () => [_node], CapacityTable.Default, NullLogger<CapacityAdvisor>.Instance);
        var collected = new TaskCompletionSource();
        var started = false;
        var early = false;
        var licence = new Collector("licence", HealthCategories.Licence, () =>
        {
            early |= !started;
            collected.TrySetResult();
            return [Reported("licence", started ? HealthStatus.Ok : HealthStatus.Error)];
        });
        var sink = new Recorder();
        using var monitor = Monitor(channel, licence, [sink], []);
        var folder = Directory.CreateTempSubdirectory("wp-health-");
        var bundles = new DiagnosticBundleBuilder([], new DirectoryBundleStore(folder.FullName), null!, () => null!, time, NullLogger<DiagnosticBundleBuilder>.Instance);
        var gate = new HealthStartGate();
        using var loops = new HealthLoops(gate, monitor, new HealthService(aggregator, advisor, store, time), new HealthLiveState(), advisor,
            new HealthHistory(store), bundles, time, NullLogger<HealthLoops>.Instance);
        try
        {
            await loops.StartAsync(Ct);
            time.Advance(NodeHealthMonitor.Interval * 3);
            monitor.Latest.ShouldBeNull("the licence is not validated yet: its state would be a false error");

            started = true;
            gate.Open();
            await collected.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await loops.StopAsync(Ct);

            early.ShouldBeFalse();
            sink.Transitions.ShouldBeEmpty();
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HLT_U_034_A_failing_sink_or_observer_stops_neither_the_others_nor_the_snapshot()
    {
        var channel = new LocalHealthSnapshotChannel();
        using var aggregator = new ClusterHealthAggregator(channel, () => [_node]);
        var after = new Recorder();
        using var monitor = Monitor(channel, new Collector("x", HealthCategories.Integrations, () => [Reported("connection.x", HealthStatus.Error)]),
            [new Failing(), after], [new Failing(), after]);

        await monitor.RunOnceAsync(At(0), Ct);

        after.Transitions.ShouldHaveSingleItem().EventKind.ShouldBe("health.error");
        after.Snapshots.ShouldBe(1);
        aggregator.Snapshot(At(1), []).Items.ShouldHaveSingleItem().Status.ShouldBe(HealthStatus.Error, "the snapshot is published");
        _logs.WithEventId(3706).Count().ShouldBe(2);
    }

    [Fact]
    public async Task HLT_U_035_Events_wait_in_order_while_the_event_log_is_unavailable_and_a_refused_one_is_dropped()
    {
        var log = new Publisher { Failure = new PipelineException(PipelineErrors.LogUnavailable("down")) };
        var sink = new SystemEventTransitionSink(log, Logger<SystemEventTransitionSink>());

        await sink.OnTransitionsAsync([Transition("a", HealthStatus.Error), Transition("b", HealthStatus.Warning)], Ct);
        log.Attempts.ShouldBe(1, "each attempt can last the append timeout: one per snapshot");
        await sink.OnTransitionsAsync([Transition("a", HealthStatus.Ok)], Ct);
        log.Published.ShouldBeEmpty();
        _logs.WithEventId(3707).Count().ShouldBe(1, "one line per outage");

        // The log is back: the next snapshot, without a transition of its own, publishes everything once.
        log.Failure = null;
        await sink.OnTransitionsAsync([], Ct);
        await sink.OnTransitionsAsync([], Ct);
        log.Published.ShouldBe([("health.error", "a"), ("health.warning", "b"), ("health.recovered", "a")]);

        // An event that can never be published does not block the next ones.
        log.Refused = "c";
        await sink.OnTransitionsAsync([Transition("c", HealthStatus.Error), Transition("d", HealthStatus.Error)], Ct);
        log.Published[^1].ShouldBe(("health.error", "d"));
        _logs.WithEventId(3704).ShouldHaveSingleItem().RenderedMessage.ShouldContain("for c ");
    }

    [Fact]
    public async Task HLT_U_035_The_oldest_event_is_dropped_beyond_the_limit()
    {
        var log = new Publisher { Failure = new PipelineException(PipelineErrors.LogUnavailable("down")) };
        var sink = new SystemEventTransitionSink(log, Logger<SystemEventTransitionSink>());

        await sink.OnTransitionsAsync([.. Enumerable.Range(0, SystemEventTransitionSink.MaxPending + 1).Select(i => Transition($"i{i}", HealthStatus.Error))], Ct);
        log.Failure = null;
        await sink.OnTransitionsAsync([], Ct);

        log.Published.Count.ShouldBe(SystemEventTransitionSink.MaxPending);
        log.Published[0].Item.ShouldBe("i1");
        _logs.WithEventId(3704).ShouldHaveSingleItem().RenderedMessage.ShouldContain("for i0 ");
    }

    [Fact]
    public async Task HLT_U_036_The_log_names_a_missing_threshold_and_leaves_a_missing_unit_out()
    {
        using var monitor = Monitor(new LocalHealthSnapshotChannel(), new Collector("x", HealthCategories.Licence,
            () => [Reported("licence", HealthStatus.Error), One("node.a.disk", HealthMetrics.NodeDiskFree, 4)]), [], []);

        await monitor.RunOnceAsync(At(0), Ct);

        _logs.WithEventId(3700).Select(e => e.RenderedMessage).ShouldBe(
            ["Health licence Error: state=0 (threshold none)", "Health node.a.disk Error: node.diskFree=4% (threshold 5)"]);
    }

    private NodeHealthMonitor Monitor(IHealthSnapshotChannel channel, IHealthCollector collector, IHealthTransitionSink[] sinks, IHealthSnapshotObserver[] observers) =>
        new(_node, [collector], new ThresholdEvaluator(() => ThresholdSet.Defaults), channel, sinks, observers, Logger<NodeHealthMonitor>());

    private ILogger<TCategory> Logger<TCategory>()
    {
        var factory = LoggerFactory.Create(b => b.AddProvider(_logs));
        return factory.CreateLogger<TCategory>();
    }

    private static HealthTransition Transition(string item, HealthStatus to) =>
        new(item, ThresholdEvaluator.StateMetric, 0, HealthStatus.Ok, to, null, null, At(0));

    private sealed class Recorder : IHealthTransitionSink, IHealthSnapshotObserver
    {
        public List<HealthTransition> Transitions { get; } = [];

        public int Snapshots { get; private set; }

        public ValueTask OnTransitionsAsync(IReadOnlyList<HealthTransition> transitions, CancellationToken ct)
        {
            Transitions.AddRange(transitions);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnSnapshotAsync(NodeHealthSnapshot snapshot, CancellationToken ct)
        {
            Snapshots++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Failing : IHealthTransitionSink, IHealthSnapshotObserver
    {
        public ValueTask OnTransitionsAsync(IReadOnlyList<HealthTransition> transitions, CancellationToken ct) => throw new InvalidOperationException("sink");

        public ValueTask OnSnapshotAsync(NodeHealthSnapshot snapshot, CancellationToken ct) => throw new InvalidOperationException("observer");
    }

    private sealed class Publisher : ISystemEventPublisher
    {
        public Exception? Failure { get; set; }

        public string? Refused { get; set; }

        public int Attempts { get; private set; }

        public List<(string Kind, string Item)> Published { get; } = [];

        public ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct) =>
            PublishAsync(Guid.CreateVersion7(), kind, payload, relatedEntity, origin, ct);

        public ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
        {
            Attempts++;
            var item = payload["item"].AsString();
            if (Failure is { } failure)
            {
                throw failure;
            }

            if (item == Refused)
            {
                throw new ArgumentException("refused", nameof(kind));
            }

            Published.Add((kind, item));
            return ValueTask.CompletedTask;
        }
    }
}
