using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Collectors;
using Watchpoint.Health.Internal.Thresholds;
using Xunit;
using static Watchpoint.Health.Tests.Readings;

namespace Watchpoint.Health.Tests;

/// <summary>HLT-U-042…044 and 046: the history jobs item (spec HLT §5).</summary>
public sealed class HistoryJobsTests
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    private readonly ThresholdEvaluator _evaluator = new(() => ThresholdSet.Defaults);
    private readonly Source _source = new();
    private static readonly HealthNode _node = new(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), "node-a", []);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Dictionary<string, HealthItem>> RunAsync(params double[] seconds)
    {
        IHealthCollector[] collectors = [new HistoryJobsCollector(_source), new HistoryPassCollector(_node, _source)];
        IReadOnlyList<HealthItem> items = [];
        foreach (var s in seconds.DefaultIfEmpty(0))
        {
            List<HealthReading> readings = [];
            foreach (var collector in collectors)
            {
                readings.AddRange(await collector.CollectAsync(At(s), Ct));
            }

            items = _evaluator.Evaluate(readings, At(s)).Items;
        }

        return items.ToDictionary(i => i.Id);
    }

    private static HistoryJobSample Job(int failures = 0, double since = 0.5, string? table = "events", HistoryJobGroup group = HistoryJobGroup.Retention,
        bool scheduled = true, TimeSpan? interval = null) =>
        new(group, table, scheduled, interval ?? _day, _day * since, failures, failures > 0 ? "2BP01" : null, _day * since);

    [Theory]
    [InlineData(0, 1.0, HealthStatus.Ok)]
    [InlineData(2, 1.0, HealthStatus.Ok)]
    [InlineData(3, 0.1, HealthStatus.Warning)]
    [InlineData(20, 0.1, HealthStatus.Error)]
    [InlineData(0, 2.0, HealthStatus.Warning)]
    [InlineData(0, 4.0, HealthStatus.Error)]
    public async Task HLT_U_042_failures_and_missed_runs_of_the_job_schedule_have_thresholds(int failures, double intervals, HealthStatus expected)
    {
        _source.Sample = new(true, [Job(failures, intervals)]);

        (await RunAsync(0, 120))["history.retention"].Status.ShouldBe(expected);
    }

    [Fact]
    public async Task HLT_U_046_a_job_not_due_yet_and_a_job_catching_up_after_an_outage_are_fine()
    {
        // A new installation: never ran, not due.
        _source.Sample = new(true, [new(HistoryJobGroup.Retention, "events", true, _day, null, 0, null, null)]);
        (await RunAsync(0, 120))["history.retention"].Status.ShouldBe(HealthStatus.Ok);

        // Five days without a run, behind only since the database is back.
        _source.Sample = new(true, [new(HistoryJobGroup.Retention, "events", true, _day, 5 * _day, 0, null, TimeSpan.FromMinutes(3))]);
        var item = (await RunAsync(240, 360))["history.retention"];
        item.Status.ShouldBe(HealthStatus.Ok);
        item.Metrics.Single(m => m.Name == HealthMetrics.HistoryJobHoursSinceSuccess).Value.ShouldBe(120m);
    }

    [Fact]
    public async Task HLT_U_043_the_item_shows_the_worst_job_and_its_own_schedule()
    {
        _source.Sample = new(true,
        [
            Job(table: "alarms"),
            // Half an hour without success: two runs of a 15 minute job, nothing for a daily one.
            Job(failures: 4, since: 0.5 / 24, table: "events_hourly", group: HistoryJobGroup.Aggregates, interval: TimeSpan.FromMinutes(15)),
            Job(group: HistoryJobGroup.Compression, scheduled: false),
        ]);

        var items = await RunAsync(0, 120);

        items["history.retention"].Status.ShouldBe(HealthStatus.Ok);
        var aggregates = items["history.aggregates"];
        aggregates.Status.ShouldBe(HealthStatus.Warning);
        aggregates.Message!.Key.ShouldBe("health.messages.historyJobFailing");
        aggregates.Message.Args["table"].ShouldBe("events_hourly");
        aggregates.Message.Args["error"].ShouldBe("2BP01");
        aggregates.Metrics.Single(m => m.Name == HealthMetrics.HistoryJobMissedRuns).Value.ShouldBe(2m);
        aggregates.Metrics.Single(m => m.Name == HealthMetrics.HistoryJobHoursSinceSuccess).Value.ShouldBe(0.5m);
        items["history.compression"].Status.ShouldBe(HealthStatus.Warning, "a job that was switched off");
    }

    [Fact]
    public async Task HLT_U_044_without_database_jobs_the_node_passes_count_and_unreadable_statistics_are_unknown()
    {
        // Not measured yet: nothing, rather than green.
        _source.Sample = new(false, []);
        (await RunAsync()).Keys.ShouldBe(["history.compression"]);

        // Without database jobs: the node passes are the node's own items; compression says it is not used.
        _source.Node = [Job(failures: 3, table: null)];
        var items = await RunAsync(0, 120);
        items.Keys.Order(StringComparer.Ordinal).ShouldBe([$"history.{_node.Id:N}.retention", "history.compression"]);
        var pass = items[$"history.{_node.Id:N}.retention"];
        pass.Status.ShouldBe(HealthStatus.Warning);
        pass.Message!.Key.ShouldBe("health.messages.historyPassFailing");
        ((IHealthCollector)new HistoryPassCollector(_node, _source)).Scope.ShouldBe(HealthScope.Node);
        new HistoryJobsCollector(_source).Scope.ShouldBe(HealthScope.Site);
        _source.Node = [];

        _source.Sample = new(null, []);
        items = await RunAsync(240);
        items.Count.ShouldBe(3);
        items.Values.ShouldAllBe(i => i.Status == HealthStatus.Unknown && i.Message!.Key == "health.messages.historyJobsUnreadable");

        // The database runs jobs but shows none of a kind.
        _source.Sample = new(true, []);
        (await RunAsync(360)).Values.ShouldAllBe(i => i.Status == HealthStatus.Unknown && i.Message!.Key == "health.messages.historyNoJob");
    }

    [Theory]
    [InlineData(null, 0, HealthStatus.Ok)]
    [InlineData(1.0, 0, HealthStatus.Ok)]
    [InlineData(2.0, 0, HealthStatus.Warning)]
    [InlineData(4.0, 0, HealthStatus.Error)]
    [InlineData(null, 3, HealthStatus.Warning)]
    public async Task HLT_U_088_the_removal_of_personal_data_is_an_item_of_the_node_and_warns_two_days_behind(double? daysBehind, int failures, HealthStatus expected)
    {
        _source.Sample = new(true, []);
        _source.Node = [new(HistoryJobGroup.Privacy, null, true, _day, null, failures, failures > 0 ? "XX000" : null, daysBehind is { } d ? _day * d : null)];

        var items = await RunAsync(0, 120, 240);

        var item = items[$"history.{_node.Id:N}.privacy"];
        item.Status.ShouldBe(expected);
        item.Label.Key.ShouldEndWith("historyPrivacyNode");

        // The database has no job of this kind and says nothing about it.
        items.Count.ShouldBe(4);
    }

    [Theory]
    [InlineData(0.5, 0, HealthStatus.Ok, null)]
    [InlineData(2.0, 0, HealthStatus.Warning, "historyArchiveWaiting")]
    [InlineData(0.5, 3, HealthStatus.Warning, "historyArchiveFailing")]
    public async Task HLT_U_089_the_archive_is_an_item_of_the_node_and_says_how_many_days_wait_since_when(double daysBehind, int failures, HealthStatus expected, string? message)
    {
        _source.Sample = new(true, []);
        _source.Node = [new(HistoryJobGroup.Archive, null, true, _day, null, failures, failures > 0 ? "marker_missing" : null, _day * daysBehind, 12)];

        var item = (await RunAsync(0, 120, 240))[$"history.{_node.Id:N}.archive"];

        item.Status.ShouldBe(expected);
        item.Label.Key.ShouldEndWith("historyArchiveNode");
        if (message is null)
        {
            item.Message.ShouldBeNull();
        }
        else
        {
            item.Message!.Key.ShouldEndWith(message);
            item.Message.Args["days"]!.ToString()!.ShouldContain("12");
        }
    }

    [Fact]
    public async Task HLT_U_090_a_node_without_an_archive_warns_while_another_has_one_and_the_archive_shows_the_size_of_the_history()
    {
        _source.Sample = new(true, []);
        _source.Node = [new(HistoryJobGroup.Archive, null, true, _day, null, 0, null, null, 0, 5_000_000_000)];
        (await RunAsync(0, 120))[$"history.{_node.Id:N}.archive"].Metrics.Single(m => m.Name == HealthMetrics.HistorySize).Value.ShouldBe(5_000_000_000m);

        _source.Node = [new(HistoryJobGroup.Archive, null, false, null, null, 0, null, null)];
        var item = (await RunAsync(240, 360, 480))[$"history.{_node.Id:N}.archive"];
        item.Status.ShouldBe(HealthStatus.Warning);
        item.Message!.Key.ShouldEndWith("historyArchiveNotHere");
    }

    private sealed class Source : IHistoryJobsHealthSource
    {
        public HistoryJobsSample Sample { get; set; } = new(false, []);

        public IReadOnlyList<HistoryJobSample> Node { get; set; } = [];

        public IReadOnlyList<HistoryJobSample> Passes() => Node;

        public ValueTask<HistoryJobsSample> SampleAsync(CancellationToken ct) => ValueTask.FromResult(Sample);
    }
}
