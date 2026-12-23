using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Collectors;
using Watchpoint.Health.Internal.Thresholds;
using Xunit;
using static Watchpoint.Health.Tests.Readings;

namespace Watchpoint.Health.Tests;

/// <summary>HLT-U-040…042: the history jobs item (spec HLT §5).</summary>
public sealed class HistoryJobsTests
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    private readonly ThresholdEvaluator _evaluator = new(() => ThresholdSet.Defaults);
    private readonly Source _source = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Dictionary<string, HealthItem>> RunAsync(params double[] seconds)
    {
        var collector = new HistoryJobsCollector(_source);
        IReadOnlyList<HealthItem> items = [];
        foreach (var s in seconds.DefaultIfEmpty(0))
        {
            items = _evaluator.Evaluate(await collector.CollectAsync(At(s), Ct), At(s)).Items;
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
    public async Task HLT_U_040_failures_and_missed_runs_of_the_job_schedule_have_thresholds(int failures, double intervals, HealthStatus expected)
    {
        _source.Sample = new(true, [Job(failures, intervals)]);

        (await RunAsync(0, 120))["history.retention"].Status.ShouldBe(expected);
    }

    [Fact]
    public async Task HLT_U_043_a_job_not_due_yet_and_a_job_catching_up_after_an_outage_are_fine()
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
    public async Task HLT_U_041_the_item_shows_the_worst_job_and_its_own_schedule()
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
    public async Task HLT_U_042_without_database_jobs_the_node_passes_count_and_unreadable_statistics_are_unknown()
    {
        // Not measured yet: nothing, rather than green.
        _source.Sample = new(false, []);
        (await RunAsync()).ShouldBeEmpty();

        _source.Sample = new(false, [Job(failures: 3, table: null)]);
        var items = await RunAsync(0, 120);
        items.Keys.ShouldBe(["history.retention"]);
        items["history.retention"].Status.ShouldBe(HealthStatus.Warning);
        items["history.retention"].Message!.Key.ShouldBe("health.messages.historyPassFailing");

        _source.Sample = new(null, []);
        items = await RunAsync(240);
        items.Count.ShouldBe(3);
        items.Values.ShouldAllBe(i => i.Status == HealthStatus.Unknown && i.Message!.Key == "health.messages.historyJobsUnreadable");

        // The database runs jobs but shows none of a kind.
        _source.Sample = new(true, []);
        (await RunAsync(360)).Values.ShouldAllBe(i => i.Status == HealthStatus.Unknown && i.Message!.Key == "health.messages.historyNoJob");
    }

    private sealed class Source : IHistoryJobsHealthSource
    {
        public HistoryJobsSample Sample { get; set; } = new(false, []);

        public ValueTask<HistoryJobsSample> SampleAsync(CancellationToken ct) => ValueTask.FromResult(Sample);
    }
}
