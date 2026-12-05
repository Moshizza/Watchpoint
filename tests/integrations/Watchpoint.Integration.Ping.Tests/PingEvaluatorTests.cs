using Shouldly;
using Watchpoint.Integration.Ping.Checks;
using Watchpoint.Integration.Ping.Evaluation;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Ping.Tests;

public sealed class PingEvaluatorTests
{
    internal static PingTarget Target(string id = "t", int downAfter = 3, int upAfter = 2, string? parent = null, CheckKind kind = CheckKind.Icmp,
        int certificateWarningDays = 30) =>
        new(id, id, kind, "10.0.0.1", null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(2), 3, downAfter, upAfter,
            TimeSpan.FromMilliseconds(200), 20, parent, kind == CheckKind.Http ? HttpOptions.Default with { CertificateWarningDays = certificateWarningDays } : null);

    private static List<TargetStatus> Run(TargetEvaluator evaluator, params RoundOutcome[] outcomes) => [.. outcomes.Select(evaluator.Apply)];

    [Fact]
    public void PING_U_013_DownAfter_and_upAfter_counters()
    {
        var evaluator = new TargetEvaluator(Target());
        const RoundOutcome bad = RoundOutcome.Bad;
        const RoundOutcome good = RoundOutcome.Good;

        Run(evaluator, bad, bad, good, bad, bad, bad).ShouldBe(
            [TargetStatus.Unknown, TargetStatus.Unknown, TargetStatus.Unknown, TargetStatus.Unknown, TargetStatus.Unknown, TargetStatus.Down]);
        Run(evaluator, good, bad, good, good).ShouldBe([TargetStatus.Down, TargetStatus.Down, TargetStatus.Down, TargetStatus.Up]);
        Run(evaluator, bad, bad, good, bad, bad, bad).ShouldBe(
            [TargetStatus.Up, TargetStatus.Up, TargetStatus.Up, TargetStatus.Up, TargetStatus.Up, TargetStatus.Down]);
    }

    [Fact]
    public void PING_U_013_Initial_good_rounds_go_up_after_upAfter()
    {
        var evaluator = new TargetEvaluator(Target(upAfter: 1));
        evaluator.Apply(RoundOutcome.Good).ShouldBe(TargetStatus.Up);
    }

    [Fact]
    public void PING_U_014_Degraded_thresholds_and_recovery()
    {
        var target = Target();
        TargetEvaluator.Classify(target, ScriptedCheck.Ok(150, 0)).ShouldBe(RoundOutcome.Good);
        TargetEvaluator.Classify(target, ScriptedCheck.Ok(250, 0)).ShouldBe(RoundOutcome.Degraded);
        TargetEvaluator.Classify(target, ScriptedCheck.Ok(10, 33.3)).ShouldBe(RoundOutcome.Degraded);
        TargetEvaluator.Classify(target, new CheckResult(true, 10, null, 200, false, null, null, 10)).ShouldBe(RoundOutcome.Degraded);
        TargetEvaluator.Classify(target, ScriptedCheck.Fail()).ShouldBe(RoundOutcome.Bad);

        var evaluator = new TargetEvaluator(target);
        Run(evaluator, RoundOutcome.Good, RoundOutcome.Good).ShouldBe([TargetStatus.Unknown, TargetStatus.Up]);
        evaluator.Apply(RoundOutcome.Degraded).ShouldBe(TargetStatus.Degraded, "degraded immediately when up");
        Run(evaluator, RoundOutcome.Good, RoundOutcome.Degraded, RoundOutcome.Good, RoundOutcome.Good)
            .ShouldBe([TargetStatus.Degraded, TargetStatus.Degraded, TargetStatus.Degraded, TargetStatus.Up], "back to up after upAfter good rounds");

        Run(evaluator, RoundOutcome.Bad, RoundOutcome.Bad, RoundOutcome.Bad).Last().ShouldBe(TargetStatus.Down);
        Run(evaluator, RoundOutcome.Degraded, RoundOutcome.Degraded).ShouldBe([TargetStatus.Down, TargetStatus.Degraded],
            "degraded rounds count as good for recovery from down");
    }

    [Fact]
    public void PING_U_015_Parent_down_masks_the_child_as_unknown_until_recovery()
    {
        var child = new TargetEvaluator(Target("cam", parent: "sw"));
        Run(child, RoundOutcome.Bad, RoundOutcome.Bad, RoundOutcome.Bad).Last().ShouldBe(TargetStatus.Down);

        child.Effective(parentDown: true).ShouldBe(new EffectiveState(TargetStatus.Unknown, true));
        child.Own.ShouldBe(TargetStatus.Down, "own counters keep running");
        child.Effective(parentDown: false).ShouldBe(new EffectiveState(TargetStatus.Down, false), "actual state once the parent recovers");

        TargetEvaluator.TransitionEvents(new EffectiveState(TargetStatus.Up, false), new EffectiveState(TargetStatus.Unknown, true)).ShouldBeEmpty();
        TargetEvaluator.TransitionEvents(new EffectiveState(TargetStatus.Unknown, true), new EffectiveState(TargetStatus.Down, false)).ShouldBeEmpty();
    }

    [Fact]
    public void PING_U_016_Transition_events_and_health()
    {
        static IReadOnlyList<string> Events(TargetStatus from, TargetStatus to) =>
            TargetEvaluator.TransitionEvents(new EffectiveState(from, false), new EffectiveState(to, false));

        Events(TargetStatus.Up, TargetStatus.Up).ShouldBeEmpty();
        Events(TargetStatus.Unknown, TargetStatus.Up).ShouldBeEmpty();
        Events(TargetStatus.Up, TargetStatus.Down).ShouldBe(["wentDown"]);
        Events(TargetStatus.Unknown, TargetStatus.Down).ShouldBe(["wentDown"]);
        Events(TargetStatus.Down, TargetStatus.Up).ShouldBe(["cameUp"]);
        Events(TargetStatus.Down, TargetStatus.Degraded).ShouldBe(["cameUp", "degraded"]);
        Events(TargetStatus.Up, TargetStatus.Degraded).ShouldBe(["degraded"]);
        Events(TargetStatus.Degraded, TargetStatus.Up).ShouldBeEmpty();

        TargetEvaluator.Health(TargetStatus.Up).ShouldBe(Connectivity.Online);
        TargetEvaluator.Health(TargetStatus.Degraded).ShouldBe(Connectivity.Degraded);
        TargetEvaluator.Health(TargetStatus.Down).ShouldBe(Connectivity.Offline);
        TargetEvaluator.Health(TargetStatus.Unknown).ShouldBe(Connectivity.Unknown);
    }

    [Fact]
    public void PING_U_011_Certificate_warning_is_due_once_per_day_within_the_warning_days()
    {
        var evaluator = new TargetEvaluator(Target(kind: CheckKind.Http));
        var now = new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero);

        evaluator.CertificateWarningDue(31, now).ShouldBeFalse();
        evaluator.CertificateWarningDue(30, now).ShouldBeTrue();
        evaluator.CertificateWarningDue(30, now.AddHours(23)).ShouldBeFalse();
        evaluator.CertificateWarningDue(29, now.AddDays(1)).ShouldBeTrue();

        var disabled = new TargetEvaluator(Target(kind: CheckKind.Http, certificateWarningDays: 0));
        disabled.CertificateWarningDue(1, now).ShouldBeFalse();
    }
}
