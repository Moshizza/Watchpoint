using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.History.Tests;

/// <summary>Retention settings, partition planning, compression parameters and aggregate routing (spec HIS §8–§10, T5.01).</summary>
[Trait("layer", "U")]
[Trait("spec", "HIS")]
public sealed class HistoryRetentionTests
{
    [Fact]
    public void HIS_U_021_Default_retention_matches_the_spec_table()
    {
        var d = HistoryRetentionSettings.Default;
        d.Events.Days.ShouldBe(365);
        d.Alarms.Days.ShouldBe(1095);
        d.Commands.Days.ShouldBe(365);
        d.PropertyChanges.Days.ShouldBe(90);
        d.Aggregates.Days.ShouldBe(1095);
        d.PersonalFields.Days.ShouldBe(90);
    }

    [Theory]
    [InlineData(HistoryRetentionCategories.Events, 6)]
    [InlineData(HistoryRetentionCategories.Events, 3651)]
    [InlineData(HistoryRetentionCategories.Alarms, 29)]
    [InlineData(HistoryRetentionCategories.Commands, 0)]
    [InlineData(HistoryRetentionCategories.PropertyChanges, 0)]
    [InlineData(HistoryRetentionCategories.Aggregates, 29)]
    [InlineData(HistoryRetentionCategories.PersonalFields, 3651)]
    public void HIS_U_022_Validate_rejects_days_outside_the_categorys_range(string category, int days)
    {
        HistoryRetentionSettings.TryValidate(category, days, eventsDays: 3650, out var reason).ShouldBeFalse();
        reason.ShouldBe("out_of_range");
        HistoryRetentionSettings.Validate(category, days, eventsDays: 3650).ShouldFailWith(HistoryErrors.InvalidRetentionCode).Args["category"].ShouldBe(category);
    }

    [Fact]
    public void HIS_U_023_Validate_rejects_an_unknown_category()
    {
        HistoryRetentionSettings.TryValidate("notACategory", 30, 365, out var reason).ShouldBeFalse();
        reason.ShouldBe("unknown_category");
    }

    [Fact]
    public void HIS_U_024_Personal_fields_retention_must_not_exceed_the_events_retention()
    {
        HistoryRetentionSettings.TryValidate(HistoryRetentionCategories.PersonalFields, 100, eventsDays: 90, out var reason).ShouldBeFalse();
        reason.ShouldBe("exceeds_category");
        HistoryRetentionSettings.TryValidate(HistoryRetentionCategories.PersonalFields, 90, eventsDays: 90, out _).ShouldBeTrue();
    }

    [Fact]
    public void HIS_U_025_Resolve_merges_valid_overrides_over_the_defaults()
    {
        var overrides = new Dictionary<string, int>
        {
            [HistoryRetentionCategories.Events] = 400,
            [HistoryRetentionCategories.PropertyChanges] = 30,
        };
        var resolved = HistoryRetentionSettings.Resolve(overrides);
        resolved.Events.Days.ShouldBe(400);
        resolved.PropertyChanges.Days.ShouldBe(30);
        resolved.Alarms.ShouldBe(HistoryRetentionSettings.Default.Alarms);
        resolved.Commands.ShouldBe(HistoryRetentionSettings.Default.Commands);
    }

    [Fact]
    public void HIS_U_026_Resolve_ignores_an_invalid_override_and_logs_a_warning()
    {
        var collector = new LogCollector();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(collector));
        var resolved = HistoryRetentionSettings.Resolve(
            new Dictionary<string, int> { [HistoryRetentionCategories.Commands] = 3 }, loggers.CreateLogger("test"));

        resolved.Commands.ShouldBe(HistoryRetentionSettings.Default.Commands);
        var warning = collector.WithEventId(3213).ShouldHaveSingleItem();
        warning.Properties["Category"].ShouldBe(HistoryRetentionCategories.Commands);
        warning.Properties["Reason"].ShouldBe("out_of_range");
    }

    [Fact]
    public void HIS_U_027_Personal_fields_override_is_checked_against_the_resolved_events_override_not_the_default()
    {
        // Events overridden down to 60 days: a personal-fields override of 75 now exceeds it, even though it is within its own range and below the default events retention.
        var overrides = new Dictionary<string, int>
        {
            [HistoryRetentionCategories.Events] = 60,
            [HistoryRetentionCategories.PersonalFields] = 75,
        };
        var collector = new LogCollector();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(collector));
        var resolved = HistoryRetentionSettings.Resolve(overrides, loggers.CreateLogger("test"));

        resolved.Events.Days.ShouldBe(60);
        resolved.PersonalFields.ShouldBe(HistoryRetentionSettings.Default.PersonalFields);
        collector.WithEventId(3213).ShouldHaveSingleItem().Properties["Reason"].ShouldBe("exceeds_category");
    }

    [Fact]
    public void HIS_U_028_ToTableRetention_expands_categories_to_table_names()
    {
        var retention = HistoryRetentionSettings.Default.ToTableRetention();
        retention["events"].ShouldBe(HistoryRetentionSettings.Default.Events);
        retention["alarms"].ShouldBe(HistoryRetentionSettings.Default.Alarms);
        retention["alarm_timeline"].ShouldBe(HistoryRetentionSettings.Default.Alarms);
        retention["commands"].ShouldBe(HistoryRetentionSettings.Default.Commands);
        retention["property_changes"].ShouldBe(HistoryRetentionSettings.Default.PropertyChanges);
        retention[HistoryAggregates.EventsHourly].ShouldBe(HistoryRetentionSettings.Default.Aggregates);
        retention[HistoryAggregates.AlarmsDaily].ShouldBe(HistoryRetentionSettings.Default.Aggregates);
        retention[HistoryAggregates.PropertyHourly].ShouldBe(HistoryRetentionSettings.Default.Aggregates);

        // Personal fields are consumed by the privacy purge (T5.02), not by retention, so they have no table.
        retention.Count.ShouldBe(8);
    }

    [Fact]
    public void HIS_U_029_PlanCreate_covers_the_month_before_the_current_one_and_three_months_ahead()
    {
        var now = new DateTimeOffset(2026, 3, 17, 10, 0, 0, TimeSpan.Zero);
        var plan = HistoryPartitionPlanner.PlanCreate("events", now);
        plan.Select(p => p.Name).ShouldBe(["events_p202602", "events_p202603", "events_p202604", "events_p202605", "events_p202606"]);
        plan[0].From.ShouldBe(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        plan[0].To.ShouldBe(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        plan[^1].To.ShouldBe(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void HIS_U_030_PlanDrop_drops_only_partitions_entirely_past_retention()
    {
        var now = new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
        var existing = new[]
        {
            new HistoryPartitionInfo("events_p202601", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero)),
            new HistoryPartitionInfo("events_p202602", new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)),
            new HistoryPartitionInfo("events_p202603", new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)),
            new HistoryPartitionInfo("events_p202606", new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)),
        };

        // Cutoff = now - 100 days = 2026-03-07: only the partition fully before it (ending 2026-02-01, i.e. p202601) is dropped;
        // p202602 (ends 2026-03-01, still before the cutoff) is also dropped, but p202603 (ends 2026-04-01, after the cutoff) is kept.
        var dropped = HistoryPartitionPlanner.PlanDrop(existing, now, TimeSpan.FromDays(100));
        dropped.Select(p => p.Name).ShouldBe(["events_p202601", "events_p202602"]);

        // A longer retention drops nothing; the current and future partitions are never dropped regardless of retention.
        HistoryPartitionPlanner.PlanDrop(existing, now, TimeSpan.FromDays(3650)).ShouldBeEmpty();

        // Parsing round-trips a real name and rejects the default partition and anything unrecognised.
        HistoryPartitionPlanner.Parse("events", "events_p202603").ShouldBe(existing[2]);
        HistoryPartitionPlanner.Parse("events", "events_default").ShouldBeNull();
        HistoryPartitionPlanner.Parse("events", "alarms_p202603").ShouldBeNull();
    }

    [Theory]
    [InlineData("events", "entity_id", 7)]
    [InlineData("alarms", "source_id", 30)]
    [InlineData("alarm_timeline", "alarm_id", 30)]
    [InlineData("commands", "device_id", 30)]
    [InlineData("property_changes", "device_id", 7)]
    public void HIS_U_031_to_035_Compression_parameters_are_fixed_per_table(string table, string segmentBy, int afterDays)
    {
        var plan = HistoryCompression.Tables.Single(p => p.Table == table);
        plan.SegmentBy.ShouldBe(segmentBy);
        plan.AfterDays.ShouldBe(afterDays);
    }

    [Fact]
    public void HIS_U_036_CanRouteSeries_routes_buckets_of_1h_or_a_multiple_never_raw_points()
    {
        HistoryAggregates.CanRouteSeries(TimeSpan.FromMinutes(30)).ShouldBeFalse();
        HistoryAggregates.CanRouteSeries(TimeSpan.FromMinutes(59)).ShouldBeFalse();
        HistoryAggregates.CanRouteSeries(TimeSpan.FromMinutes(60)).ShouldBeTrue();
        HistoryAggregates.CanRouteSeries(TimeSpan.FromMinutes(90)).ShouldBeFalse();
        HistoryAggregates.CanRouteSeries(TimeSpan.FromMinutes(120)).ShouldBeTrue();
        HistoryAggregates.CanRouteSeries(null).ShouldBeFalse();
    }

    [Fact]
    public void HIS_U_037_TryRouteCount_routes_events_within_its_aggregates_dimensions()
    {
        HistoryAggregates.TryRouteCount("events", TimeSpan.FromHours(2), ["location_id", "kind"], [], out var aggregate).ShouldBeTrue();
        aggregate.ShouldBe(HistoryAggregates.EventsHourly);

        // A group-by column the aggregate does not carry (entity_id) blocks routing.
        HistoryAggregates.TryRouteCount("events", TimeSpan.FromHours(1), ["entity_id"], [], out _).ShouldBeFalse();

        // A bucket that is not a whole multiple of the aggregate's own bucket blocks routing.
        HistoryAggregates.TryRouteCount("events", TimeSpan.FromMinutes(90), ["kind"], [], out _).ShouldBeFalse();
    }

    [Fact]
    public void HIS_U_038_TryRouteCount_routes_alarms_to_the_daily_aggregate_commands_never_route()
    {
        HistoryAggregates.TryRouteCount("alarms", TimeSpan.FromDays(1), ["rule_key", "priority_final"], [], out var aggregate).ShouldBeTrue();
        aggregate.ShouldBe(HistoryAggregates.AlarmsDaily);
        HistoryAggregates.TryRouteCount("alarms", TimeSpan.FromHours(12), ["rule_key"], [], out _).ShouldBeFalse();
        HistoryAggregates.TryRouteCount("commands", TimeSpan.FromDays(1), [], [], out _).ShouldBeFalse();
    }

    [Fact]
    public void HIS_U_039_TryRouteCount_also_checks_filter_columns_against_the_aggregates_dimensions()
    {
        HistoryAggregates.TryRouteCount("events", TimeSpan.FromHours(1), [], ["severity"], out _).ShouldBeTrue();
        HistoryAggregates.TryRouteCount("events", TimeSpan.FromHours(1), [], ["entity_id"], out _).ShouldBeFalse();
    }

    [Fact]
    public void HIS_U_040_Aggregate_window_starts_at_the_watermark_minus_the_margin_and_ends_at_now_minus_lag()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var lag = TimeSpan.FromMinutes(5);
        var margin = TimeSpan.FromHours(3);

        // No watermark yet: the window starts margin before its own end.
        var first = HistoryAggregateWindow.Compute(null, now, lag, margin);
        first.To.ShouldBe(now - lag);
        first.From.ShouldBe(first.To - margin);

        // A watermark well in the past: the window starts margin before it, not before "now".
        var watermark = now.AddHours(-1);
        var next = HistoryAggregateWindow.Compute(watermark, now, lag, margin);
        next.From.ShouldBe(watermark - margin);
        next.To.ShouldBe(now - lag);

        // With no margin, the window is exactly [watermark, now - lag): nothing is recomputed, only the new part.
        var noMargin = HistoryAggregateWindow.Compute(watermark, now, lag, TimeSpan.Zero);
        noMargin.From.ShouldBe(watermark);
        noMargin.To.ShouldBe(now - lag);
    }
}
