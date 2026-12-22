using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Thresholds;
using Xunit;
using static Watchpoint.Health.Tests.Readings;

namespace Watchpoint.Health.Tests;

public sealed class ThresholdTests
{
    private readonly ThresholdEvaluator _evaluator = new(() => ThresholdSet.Defaults);

    private HealthStatus Cpu(double seconds, decimal value) => _evaluator.Evaluate([One("node.a.cpu", HealthMetrics.NodeCpu, value)], At(seconds)).Items[0].Status;

    [Fact]
    public void HLT_U_013_Sustained_thresholds_raise_after_their_duration_and_recover_with_hysteresis()
    {
        // CPU 80/95 % sustained 2 min.
        Cpu(0, 85).ShouldBe(HealthStatus.Ok);
        Cpu(60, 85).ShouldBe(HealthStatus.Ok, "breached for one minute only");
        Cpu(120, 85).ShouldBe(HealthStatus.Warning, "breached for two minutes");

        // A dip below the threshold restarts the sustain count of the next level.
        Cpu(130, 96).ShouldBe(HealthStatus.Warning);
        Cpu(140, 90).ShouldBe(HealthStatus.Warning);
        Cpu(150, 96).ShouldBe(HealthStatus.Warning);
        Cpu(269, 96).ShouldBe(HealthStatus.Warning);
        Cpu(270, 96).ShouldBe(HealthStatus.Error);

        // Recovery: below the thresholds but within 10 % of them holds the level.
        Cpu(280, 70).ShouldBe(HealthStatus.Error, "recovery takes two minutes");
        Cpu(400, 74).ShouldBe(HealthStatus.Warning, "two minutes below 90 % of the error threshold; 74 holds against the warning recovery band (72)");
        Cpu(600, 74).ShouldBe(HealthStatus.Warning, "74 ≥ 72 never recovers");
        Cpu(610, 71).ShouldBe(HealthStatus.Warning);
        Cpu(729, 71).ShouldBe(HealthStatus.Warning);
        Cpu(730, 71).ShouldBe(HealthStatus.Ok);
    }

    [Fact]
    public void HLT_U_013_Immediate_thresholds_apply_at_once_and_below_rules_use_the_upper_recovery_band()
    {
        HealthStatus Disk(double seconds, decimal free) =>
            _evaluator.Evaluate([One("node.a.disk./data", HealthMetrics.NodeDiskFree, free)], At(seconds)).Items[0].Status;

        Disk(0, 20).ShouldBe(HealthStatus.Ok);
        Disk(10, 14).ShouldBe(HealthStatus.Warning, "15 % free is an immediate warning");
        Disk(20, 4).ShouldBe(HealthStatus.Error, "5 % free is an immediate error");
        Disk(30, 16).ShouldBe(HealthStatus.Error, "16 % is below 110 % of 15: still within the warning band");
        Disk(150, 16).ShouldBe(HealthStatus.Warning, "two minutes away from the error band (5.5 %)");
        Disk(160, 17).ShouldBe(HealthStatus.Warning);
        Disk(279, 17).ShouldBe(HealthStatus.Warning);
        Disk(280, 17).ShouldBe(HealthStatus.Ok, "two minutes above 16.5 %");
    }

    [Fact]
    public void HLT_U_013_Readings_carry_configuration_dependent_thresholds_and_reported_states_combine()
    {
        var reading = new HealthReading("log.retention", HealthCategories.EventLog, new("health.items.test", new Dictionary<string, object?>()),
            [new MetricReading(HealthMetrics.LogEffectiveRetention, 3600, "s", Warning: 86_400, Error: 600)], HealthStatus.Warning);
        var item = _evaluator.Evaluate([reading], At(0)).Items[0];

        item.Status.ShouldBe(HealthStatus.Warning);
        item.Metrics.ShouldHaveSingleItem().ShouldBe(new HealthMetric(HealthMetrics.LogEffectiveRetention, 3600, "s", 86_400, 600));
        _evaluator.Evaluate([Reported("connection.x", HealthStatus.Error) with { Metrics = [new MetricReading(HealthMetrics.NodeCpu, 10, "%")] }], At(0))
            .Items[0].Status.ShouldBe(HealthStatus.Error, "a reported state wins over metrics within their thresholds");
    }

    [Fact]
    public void HLT_U_014_System_events_are_emitted_on_transitions_only()
    {
        var events = new List<HealthTransition>();
        void Run(double seconds, decimal value, HealthStatus? state = null)
        {
            var readings = new List<HealthReading> { One("node.a.cpu", HealthMetrics.NodeCpu, value) };
            if (state is { } s)
            {
                readings.Add(Reported("connection.x", s));
            }

            events.AddRange(_evaluator.Evaluate(readings, At(seconds)).Transitions);
        }

        Run(0, 99, HealthStatus.Ok);
        for (var s = 10; s <= 200; s += 10)
        {
            Run(s, 99, HealthStatus.Ok);
        }

        Run(210, 10, HealthStatus.Error);
        Run(220, 10, HealthStatus.Error);
        Run(230, 10, HealthStatus.Unknown);
        Run(240, 10, HealthStatus.Error);
        Run(400, 10, HealthStatus.Ok);                             // CPU two minutes in the recovery band since 210
        Run(410, 10, HealthStatus.Ok);

        events.Select(e => (e.ItemId, e.EventKind, e.At)).ShouldBe(
        [
            ("node.a.cpu", HealthEventKinds.Error, At(120)),
            ("connection.x", HealthEventKinds.Error, At(210)),
            ("node.a.cpu", HealthEventKinds.Recovered, At(400)),
            ("connection.x", HealthEventKinds.Recovered, At(400)),
        ]);
        var raised = events[0];
        raised.Metric.ShouldBe(HealthMetrics.NodeCpu);
        raised.Value.ShouldBe(99);
        raised.Threshold.ShouldBe(95);
        raised.From.ShouldBe(HealthStatus.Ok);
        events[1].Metric.ShouldBe(ThresholdEvaluator.StateMetric);
    }

    [Fact]
    public void HLT_U_015_Thresholds_document_is_validated_and_overrides_defaults_per_metric()
    {
        ThresholdSet.Validate(new HealthThresholds([new ThresholdRule(HealthMetrics.NodeCpu, ThresholdDirection.Above, 70, 90, TimeSpan.FromMinutes(5))]))
            .IsSuccess.ShouldBeTrue();

        var invalid = ThresholdSet.Validate(new HealthThresholds(
        [
            new ThresholdRule("node.unknown", ThresholdDirection.Above, 1, 2, TimeSpan.Zero),
            new ThresholdRule(HealthMetrics.NodeCpu, ThresholdDirection.Above, 90, 80, TimeSpan.Zero),
            new ThresholdRule(HealthMetrics.NodeCpu, ThresholdDirection.Below, null, null, TimeSpan.FromHours(2)),
            new ThresholdRule(HealthMetrics.NodeDiskFree, ThresholdDirection.Below, 5, 10, TimeSpan.Zero),
            new ThresholdRule(HealthMetrics.DbLatencyP95, ThresholdDirection.Above, -1, null, TimeSpan.Zero),
        ]));
        invalid.IsSuccess.ShouldBeFalse();
        invalid.Error.Code.Value.ShouldBe(HealthErrors.ThresholdsInvalidCode);
        invalid.Error.FieldErrors.Select(f => (f.Path, f.Code.Value)).ShouldBe(
        [
            ("/rules/0/metric", "health.thresholds.unknown_metric"),
            ("/rules/1/error", "health.thresholds.order"),
            ("/rules/2/metric", "health.thresholds.duplicate_metric"),
            ("/rules/2/direction", "health.thresholds.direction_fixed"),
            ("/rules/2", "health.thresholds.no_threshold"),
            ("/rules/2/sustain", "health.thresholds.sustain_range"),
            ("/rules/3/error", "health.thresholds.order"),
            ("/rules/4/warning", "health.thresholds.negative"),
        ]);

        // A site override replaces the default of its metric only.
        var site = ThresholdSet.From(new HealthThresholds([new ThresholdRule(HealthMetrics.NodeCpu, ThresholdDirection.Above, 50, 60, TimeSpan.Zero)]));
        var evaluator = new ThresholdEvaluator(() => site);
        var items = evaluator.Evaluate([One("node.a.cpu", HealthMetrics.NodeCpu, 55), One("node.a.memory", HealthMetrics.NodeMemory, 85)], At(0)).Items;
        items[0].Status.ShouldBe(HealthStatus.Warning, "50 % immediate on this site");
        items[0].Metrics[0].Warning.ShouldBe(50);
        items[1].Status.ShouldBe(HealthStatus.Ok, "memory keeps its default sustain of two minutes");
        items[1].Metrics[0].Warning.ShouldBe(80);
    }
}
