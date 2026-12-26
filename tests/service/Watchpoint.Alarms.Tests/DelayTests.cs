using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Start and end delays, time-dependent re-evaluation, tick budget and composite bounds (spec ALM §10, ALM-U-071…078).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class DelayTests
{
    private static readonly RuleTrigger _heldOpen = new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\"");

    private static List<AlarmRequest.Raise> Raises(IEnumerable<AlarmRequest> requests) => [.. requests.OfType<AlarmRequest.Raise>()];

    private static List<AlarmRequest.Resolve> Resolves(IEnumerable<AlarmRequest> requests) => [.. requests.OfType<AlarmRequest.Resolve>()];

    private static IReadOnlyList<AlarmRequest> Held(Harness h, DeviceId device, int seconds, string position = "heldOpen")
    {
        h.Devices.Position(device, position);
        return h.Evaluator.Process(Harness.State(device, seconds));
    }

    [Fact]
    public void ALM_U_071_StartDelay_raises_after_the_condition_stayed_true_for_the_delay()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(_heldOpen, start: TimeSpan.FromSeconds(60)));

        Held(h, Ids.D1, 0).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Tick(30)).ShouldBeEmpty();
        Held(h, Ids.D1, 45).ShouldBeEmpty();
        var raised = Raises(h.Evaluator.Process(Harness.Tick(60))).ShouldHaveSingleItem();

        raised.Rule.ShouldBe(rule.Rule.Id);
        raised.At.ShouldBe(Ids.T0.AddSeconds(60));
    }

    [Fact]
    public void ALM_U_072_StartDelay_interrupted_is_cancelled_without_a_record()
    {
        var h = new Harness();
        h.Load(Harness.Rule(_heldOpen, start: TimeSpan.FromSeconds(60)));

        Held(h, Ids.D1, 0).ShouldBeEmpty();
        Held(h, Ids.D1, 30, "closed").ShouldBeEmpty();
        h.Evaluator.Process(Harness.Tick(60)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Tick(120)).ShouldBeEmpty();

        h.Evaluator.Export().States.ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_073_EndDelay_is_symmetrical()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(_heldOpen, end: TimeSpan.FromSeconds(60)));

        Raises(Held(h, Ids.D1, 0)).ShouldHaveSingleItem();
        Held(h, Ids.D1, 10, "closed").ShouldBeEmpty();
        Held(h, Ids.D1, 40).ShouldBeEmpty();               // back within the delay: stays active, no new raise
        Held(h, Ids.D1, 50, "closed").ShouldBeEmpty();
        h.Evaluator.Process(Harness.Tick(100)).ShouldBeEmpty();
        var resolved = Resolves(h.Evaluator.Process(Harness.Tick(110))).ShouldHaveSingleItem();

        resolved.Rule.ShouldBe(rule.Rule.Id);
        resolved.At.ShouldBe(Ids.T0.AddSeconds(110));
    }

    [Fact]
    public void ALM_U_074_Event_trigger_with_a_StartDelay_is_cancelled_by_its_end_event()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
            start: TimeSpan.FromSeconds(30)));

        h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1, 0)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Event("doorPosition.closedAgain", Ids.D1, 10)).ShouldBeEmpty();   // ended in time: nothing at all
        h.Evaluator.Process(Harness.Tick(40)).ShouldBeEmpty();

        h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1, 50)).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1, 55)).ShouldBeEmpty();        // a repeat while waiting changes nothing
        h.Evaluator.Process(Harness.Tick(70)).ShouldBeEmpty();
        var raised = Raises(h.Evaluator.Process(Harness.Tick(85))).ShouldHaveSingleItem();
        raised.At.ShouldBe(Ids.T0.AddSeconds(80));

        // Now open: the end event resolves it.
        Resolves(h.Evaluator.Process(Harness.Event("doorPosition.closedAgain", Ids.D1, 90))).ShouldHaveSingleItem().Rule.ShouldBe(rule.Rule.Id);
    }

    [Fact]
    public void ALM_U_074_Pending_event_alarm_survives_the_snapshot()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate()), start: TimeSpan.FromSeconds(30)));
        h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1, 0)).ShouldBeEmpty();

        var restored = h.NewEvaluator();
        restored.Import(h.Evaluator.Export());
        var requests = restored.Process(Harness.Tick(30));

        requests.Select(r => r.GetType().Name).ShouldBe(["Raise", "Resolve"]);
    }

    [Fact]
    public void ALM_U_075_Time_dependent_condition_is_re_evaluated_on_ticks()
    {
        var h = new Harness();
        h.Load(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\" && now > timestamp(\"2026-12-05T10:01:00Z\")")));

        Held(h, Ids.D1, 0).ShouldBeEmpty();
        h.Evaluator.Process(Harness.Tick(30)).ShouldBeEmpty();
        var raised = Raises(h.Evaluator.Process(Harness.Tick(61))).ShouldHaveSingleItem();

        raised.Source.ShouldBe(Ids.D1);
        raised.At.ShouldBe(Ids.T0.AddSeconds(61));
        h.Evaluator.Process(Harness.Tick(62)).ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_076_Calendar_edges_re_evaluate_gated_rules()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(_heldOpen) with { ActiveCalendar = "office-hours" });

        Held(h, Ids.D1, 0).ShouldBeEmpty();                        // calendar closed
        h.Calendars.Active.Add("office-hours");
        Raises(h.Evaluator.Process(Harness.Tick(10))).ShouldHaveSingleItem().Rule.ShouldBe(rule.Rule.Id);
        h.Calendars.Active.Remove("office-hours");
        Resolves(h.Evaluator.Process(Harness.Tick(20))).ShouldHaveSingleItem().Rule.ShouldBe(rule.Rule.Id);
    }

    [Fact]
    public void ALM_U_261_Another_time_zone_of_the_site_re_evaluates_the_rules_that_ask_for_the_hour()
    {
        var h = new Harness();
        var rule = h.Load(Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\" && now.hour() == 11")));

        Held(h, Ids.D1, 0).ShouldBeEmpty();                        // 10:00 in UTC
        h.Zone = SiteTimeZone.FromIana("Europe/Paris").Value;
        Raises(h.Evaluator.Process(Harness.Tick(10))).ShouldHaveSingleItem().Rule.ShouldBe(rule.Rule.Id);
        h.Zone = SiteTimeZone.FromIana("Asia/Tokyo").Value;
        Resolves(h.Evaluator.Process(Harness.Tick(20))).ShouldHaveSingleItem().Rule.ShouldBe(rule.Rule.Id);
    }

    [Fact]
    public void ALM_U_077_Tick_budget_defers_the_rest_to_the_next_tick()
    {
        var h = new Harness();
        h.UseEvaluator(h.NewEvaluator(tickBudget: 2));
        h.Load(Harness.Rule(_heldOpen, start: TimeSpan.FromSeconds(10)));
        foreach (var d in new[] { Ids.D1, Ids.D2, Ids.D3 })
        {
            Held(h, d, 0).ShouldBeEmpty();
        }

        var first = Raises(h.Evaluator.Process(Harness.Tick(10)));
        var second = Raises(h.Evaluator.Process(Harness.Tick(11)));

        first.Count.ShouldBe(2);
        second.ShouldHaveSingleItem();
        first.Concat(second).Select(r => r.Source).ShouldBe([Ids.D1, Ids.D2, Ids.D3], ignoreOrder: true);
    }

    [Fact]
    public void ALM_U_078_Composite_windows_are_bounded_and_the_oldest_keys_evicted()
    {
        var h = new Harness();
        h.UseEvaluator(h.NewEvaluator(5000, maxKeysPerRule: 10));
        var rule = h.Load(Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 2, TimeSpan.FromMinutes(10), PerDevice: true, new EndMode.Immediate())));
        var devices = Enumerable.Range(0, 12).Select(_ => DeviceId.New()).ToList();
        foreach (var (d, i) in devices.Select((d, i) => (d, i)))
        {
            h.Facts.Add(d, Ids.Root);
            h.Evaluator.Process(Harness.Event("accessEvents.denied", d, i)).ShouldBeEmpty();
        }

        h.Evaluator.Export().Counts.Count.ShouldBeLessThanOrEqualTo(10);
        h.Evictions.ShouldNotBeEmpty();
        h.Evictions.ShouldAllBe(e => e.Rule == rule.Rule.Id);

        // The oldest device's window was dropped: its second denial starts again; the newest still counts.
        h.Evaluator.Process(Harness.Event("accessEvents.denied", devices[0], 20)).ShouldBeEmpty();
        Raises(h.Evaluator.Process(Harness.Event("accessEvents.denied", devices[^1], 21))).ShouldHaveSingleItem().Source.ShouldBe(devices[^1]);
        RuleEvaluator.DefaultMaxKeysPerRule.ShouldBe(10_000);
    }
}
