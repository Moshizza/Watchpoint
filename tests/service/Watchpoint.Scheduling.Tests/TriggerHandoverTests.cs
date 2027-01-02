using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Scheduling.Internal;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Scheduling.Tests;

/// <summary>Time triggers over a restart and a change of the node that fires them (spec SCH §5, T2.08b).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCH")]
public sealed class TriggerHandoverTests : IDisposable
{
    private static readonly DateTimeOffset _start = new(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = TestTime.CreateProvider(_start);
    private readonly InMemoryTriggerStateStore _store = new();
    private readonly List<TimeTriggerService> _nodes = [];
    private readonly List<TriggerFired> _fired = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _nodes.ForEach(n => n.Dispose());

    [Fact]
    public void SCH_U_036_A_one_shot_missed_while_the_node_was_down_fires_once()
    {
        var at = new TriggerSpec.At(_start.AddMinutes(10));
        var first = Node();
        Register(first, at, MissedPolicy.FireOnce);
        first.Dispose();
        _time.Advance(TimeSpan.FromHours(3));

        Register(Node(), at, MissedPolicy.FireOnce);

        _fired.ShouldHaveSingleItem().ShouldBe(new TriggerFired("owner", "key", at.Utc, _start.AddHours(3), true));
        Register(Node(), at, MissedPolicy.FireOnce);
        _fired.Count.ShouldBe(1, "handled: the next restart knows");
    }

    [Fact]
    public void SCH_U_037_A_recurring_trigger_that_never_fired_before_the_stop_is_caught_up()
    {
        var hourly = new TriggerSpec.Cron("30 * * * *", "UTC");
        var first = Node();
        Register(first, hourly, MissedPolicy.FireOnce);
        first.Dispose();
        _time.Advance(TimeSpan.FromHours(3));

        Register(Node(), hourly, MissedPolicy.FireOnce);

        _fired.ShouldHaveSingleItem().CatchUp.ShouldBeTrue("three missed, fired once");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(5, 0)]
    public void SCH_U_038_A_Skip_trigger_missed_for_less_than_the_grace_still_fires(int minutesLate, int expected)
    {
        var halfPast = new TriggerSpec.Cron("30 * * * *", "UTC");
        var first = Node();
        Register(first, halfPast, MissedPolicy.Skip);
        first.Dispose();
        _time.Advance(TimeSpan.FromMinutes(30 + minutesLate));

        Register(Node(), halfPast, MissedPolicy.Skip);

        _fired.Count.ShouldBe(expected);
    }

    [Fact]
    public async Task SCH_U_039_One_node_fires_and_a_takeover_neither_repeats_nor_loses_an_occurrence()
    {
        var hourly = new TriggerSpec.Cron("30 * * * *", "UTC");
        TimeTriggerService a = Node(active: false), b = Node(active: false);
        List<string> by = [];
        a.Register("owner", "key", hourly, MissedPolicy.Skip, (f, _) => Record("a", f));
        b.Register("owner", "key", hourly, MissedPolicy.Skip, (f, _) => Record("b", f));
        await a.ActivateAsync(CancellationToken.None);

        _time.Advance(TimeSpan.FromMinutes(30));
        by.ShouldBe(["a 08:30"], "the other node waits");

        // Lost right after it fired: the new node knows.
        a.Deactivate();
        await b.ActivateAsync(CancellationToken.None);
        by.Count.ShouldBe(1);

        // Nobody has the lease at half past nine: the new holder fires it, late.
        b.Deactivate();
        _time.Advance(TimeSpan.FromMinutes(60.5));
        by.Count.ShouldBe(1);
        await a.ActivateAsync(CancellationToken.None);
        by.ShouldBe(["a 08:30", "a 09:30"]);

        _time.Advance(TimeSpan.FromHours(1));
        by.ShouldBe(["a 08:30", "a 09:30", "a 10:30"]);

        ValueTask Record(string node, TriggerFired fired)
        {
            by.Add(node + " " + fired.ScheduledAt.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task SCH_U_040_An_occurrence_cut_off_by_the_loss_of_the_lease_comes_again_on_the_next_node_with_the_same_time()
    {
        var at = new TriggerSpec.At(_start.AddMinutes(10));
        TimeTriggerService a = Node(active: false), b = Node(active: false);
        using var lost = new CancellationTokenSource();
        a.Register("owner", "key", at, MissedPolicy.FireOnce, async (_, ct) => await Task.Delay(Timeout.InfiniteTimeSpan, _time, ct));
        Register(b, at, MissedPolicy.FireOnce);
        await a.ActivateAsync(lost.Token);
        _time.Advance(TimeSpan.FromMinutes(10));

        await lost.CancelAsync();
        a.Deactivate();
        await b.ActivateAsync(CancellationToken.None);

        _fired.ShouldHaveSingleItem().ScheduledAt.ShouldBe(at.Utc);
    }

    [Theory]
    [InlineData(MissedPolicy.FireOnce, 3)]
    [InlineData(MissedPolicy.Skip, 1)]
    public async Task SCH_U_041_A_callback_that_fails_is_tried_again_when_it_must_not_be_missed(MissedPolicy missed, int expected)
    {
        var node = Node();
        var calls = 0;
        node.Register("owner", "key", new TriggerSpec.At(_start.AddMinutes(1)), missed,
            (_, _) => ++calls < 3 ? throw new InvalidOperationException("the database is away") : ValueTask.CompletedTask);

        for (var minute = 0; minute < 6; minute++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        await Eventually.UntilAsync(() => calls == expected, because: "tried again until it succeeds", ct: Ct);
        await Eventually.UntilAsync(async () => (await _store.GetAsync("owner", "key", Ct))?.HandledUpTo == _start.AddMinutes(1), because: "handled", ct: Ct);
    }

    [Fact]
    public void SCH_U_042_A_trigger_months_ahead_can_be_registered()
    {
        // The timers of the system take at most about 49 days.
        using var node = new TimeTriggerService(TimeProvider.System, new CalendarService(NullLogger<CalendarService>.Instance), _store,
            new DefaultLocationGeoProvider(), NullLogger<TimeTriggerService>.Instance);
        var at = TimeProvider.System.GetUtcNow().AddDays(200);

        Should.NotThrow(() => node.Register("owner", "key", new TriggerSpec.At(at), MissedPolicy.FireOnce, (_, _) => ValueTask.CompletedTask));

        node.NextFire("owner", "key").ShouldBe(at);
    }

    [Fact]
    public void SCH_U_043_A_registration_replaces_the_one_before_with_the_same_key()
    {
        var node = Node();
        var before = Register(node, new TriggerSpec.At(_start.AddMinutes(5)), MissedPolicy.FireOnce);
        Register(node, new TriggerSpec.At(_start.AddMinutes(10)), MissedPolicy.FireOnce);
        before.Dispose();

        _time.Advance(TimeSpan.FromMinutes(20));

        _fired.ShouldHaveSingleItem().ScheduledAt.ShouldBe(_start.AddMinutes(10));
    }

    [Fact]
    public async Task SCH_U_044_The_holder_of_the_lease_asks_the_owners_for_their_triggers()
    {
        var node = Node(active: false);
        using var gate = new Gate();
        var owner = new Owner(node, _fired);
        await using var runner = new SchedulerRunner(node, gate, () => [new BrokenOwner(), owner], _time, NullLogger<SchedulerRunner>.Instance);
        runner.Start();
        await Eventually.UntilAsync(() => gate.Waiting, because: "it waits for the lease", ct: Ct);
        owner.Asked.ShouldBe(0);

        gate.Grant();
        await Eventually.UntilAsync(() => owner.Asked == 1, because: "asked when the node takes the lease", ct: Ct);

        // Another node takes a request: this one finds it within a minute, and fires it although it is late.
        owner.At = _start.AddSeconds(30);
        await Eventually.UntilAsync(() =>
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            return _fired.Count == 1;
        }, because: "found and fired", ct: Ct);
        _fired[0].ScheduledAt.ShouldBe(_start.AddSeconds(30));

        gate.Lose();
        await Eventually.UntilAsync(() => gate.Waiting, because: "it waits for the lease again", ct: Ct);
        var asked = owner.Asked;
        _time.Advance(TimeSpan.FromMinutes(5));
        owner.Asked.ShouldBe(asked);
    }

    [Fact]
    public async Task SCH_U_058_A_clock_that_is_set_ahead_is_seen_within_a_minute()
    {
        var node = Node(active: false);
        using var gate = new Gate();
        await using var runner = new SchedulerRunner(node, gate, () => [], _time, NullLogger<SchedulerRunner>.Instance);
        Register(node, new TriggerSpec.At(_start.AddHours(3)), MissedPolicy.FireOnce);
        node.Register("owner", "hourly", new TriggerSpec.Cron("0 * * * *", "UTC"), MissedPolicy.Skip, (_, _) => ValueTask.CompletedTask);
        runner.Start();
        gate.Grant();
        await Eventually.UntilAsync(async () => await _store.GetAsync("owner", "hourly", Ct) is not null, because: "it fires the triggers", ct: Ct);

        // The timer waits three hours of the time that passes, and the clock is there already.
        _time.AdjustTime(_start.AddHours(3));
        var passed = 0;
        await Eventually.UntilAsync(() =>
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            passed++;
            return _fired.Count == 1;
        }, because: "seen", ct: Ct);
        passed.ShouldBeLessThan(3600);
    }

    [Fact]
    public void SCH_U_045_FireLast_fires_the_last_one_missed_and_says_how_many_were_left_out()
    {
        var hourly = new TriggerSpec.Cron("30 * * * *", "UTC");
        var first = Node();
        Register(first, hourly, MissedPolicy.FireLast);
        first.Dispose();
        _time.Advance(new TimeSpan(3, 31, 0));

        var second = Node();
        Register(second, hourly, MissedPolicy.FireLast);

        var last = new TriggerFired("owner", "key", new(2026, 1, 5, 11, 30, 0, TimeSpan.Zero), _start + new TimeSpan(3, 31, 0), true, 3, new(2026, 1, 5, 8, 30, 0, TimeSpan.Zero));
        _fired.ShouldHaveSingleItem().ShouldBe(last, "a minute old: the three before it are the ones nobody needs any more");
        Register(Node(), hourly, MissedPolicy.FireLast);
        _fired.Count.ShouldBe(1, "handled: the next restart knows");

        // The machine stands still for two hours, and the node goes on as if nothing had been.
        second.ProcessDue(new(2026, 1, 5, 13, 31, 0, TimeSpan.Zero));
        (_fired[^1].ScheduledAt.Hour, _fired[^1].LeftOut, _fired.Count).ShouldBe((13, 1, 2));

        // Every minute for a year: it does not take a year.
        var minutes = new TriggerSpec.Cron("* * * * *", "UTC");
        _nodes.ForEach(n => n.Dispose());
        _time.Advance(TimeSpan.FromDays(365));
        Register(Node(), minutes, MissedPolicy.FireLast);
        _fired[^1].ScheduledAt.ShouldBe(_time.GetUtcNow());
        _fired[^1].LeftOut.ShouldBeGreaterThanOrEqualTo(10_000);
    }

    [Fact]
    public void SCH_U_046_The_sun_of_a_point_also_when_the_offset_leads_over_midnight()
    {
        // Casablanca, 5 January 2026: the sun sets at 17:36 UTC.
        var node = Node();
        var casablanca = new GeoPoint(33.5731, -7.5898, null);
        node.Register("owner", "sunset", new TriggerSpec.Sun(SunEvent.Sunset, TimeSpan.Zero, null, casablanca), MissedPolicy.Skip, (_, _) => ValueTask.CompletedTask);
        node.NextFire("owner", "sunset")!.Value.ShouldBe(new DateTimeOffset(2026, 1, 5, 17, 36, 0, TimeSpan.Zero), TimeSpan.FromMinutes(1));

        // Eight hours later it is past midnight: at 0:30 that of the day before is still to come.
        _time.Advance(new TimeSpan(16, 30, 0));
        node.Register("owner", "night", new TriggerSpec.Sun(SunEvent.Sunset, TimeSpan.FromHours(8), null, casablanca), MissedPolicy.Skip, (_, _) => ValueTask.CompletedTask);
        node.NextFire("owner", "night")!.Value.ShouldBe(new DateTimeOffset(2026, 1, 6, 1, 36, 0, TimeSpan.Zero), TimeSpan.FromMinutes(2));
    }

    [Theory]
    [InlineData("0 18 * * 1-5", true, true)]
    [InlineData("0 0 29 2 *", true, true)]
    [InlineData("0 0 30 2 *", true, false)]
    [InlineData("0 0 18 * * 1-5", false, false)]
    [InlineData("@daily", false, false)]
    [InlineData("61 * * * *", false, false)]
    public void SCH_U_047_A_cron_expression_that_can_be_read_and_one_that_ever_fires(string expression, bool cron, bool fires)
    {
        TimeTriggerService.IsCron(expression).ShouldBe(cron);
        if (cron)
        {
            TimeTriggerService.EverFires(new TriggerSpec.Cron(expression, null)).ShouldBe(fires);
        }

        TimeTriggerService.EverFires(new TriggerSpec.Sun(SunEvent.Sunrise, TimeSpan.Zero, null, new GeoPoint(69.6, 18.9, null))).ShouldBeTrue("for a part of the year");
        TimeTriggerService.EverFires(new TriggerSpec.Sun(SunEvent.Sunrise, TimeSpan.Zero, null, new GeoPoint(90, 0, null))).ShouldBeFalse();
    }

    [Fact]
    public async Task SCH_U_075_Triggers_with_a_lease_of_their_own_fire_where_it_is_held()
    {
        var gate = new TestLeaseGate();
        var owner = new Owner(null!, _fired) { At = _start.AddMinutes(10) };
        var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(_time).AddSingleton<ICalendarService>(new CalendarService(NullLogger<CalendarService>.Instance))
            .AddSingleton<ITriggerStateStore>(_store).AddSingleton<ILocationGeoProvider>(new DefaultLocationGeoProvider()).AddSingleton<ILeaseGate>(gate);
        await using var provider = services.BuildServiceProvider();
        await using var triggers = new LeasedTimeTriggers(provider, "work", owner);
        owner.Node = triggers.Triggers;
        triggers.Start();

        // The lease of the triggers of the site says nothing here.
        gate.Gain(SchedulerRunner.LeaseName);
        _time.Advance(TimeSpan.FromMinutes(10));
        owner.Asked.ShouldBe(0);
        _fired.ShouldBeEmpty();

        gate.Gain("work");
        await Eventually.UntilAsync(() => _fired.Count == 1, because: "it fires, late", ct: Ct);
        await Eventually.UntilAsync(async () => await _store.GetAsync("owner", "key", Ct) is { Fired.Count: > 0 }, because: "the next node knows", ct: Ct);
        _fired[0].ScheduledAt.ShouldBe(_start.AddMinutes(10));
    }

    private TimeTriggerService Node(bool active = true)
    {
        var node = new TimeTriggerService(_time, new CalendarService(NullLogger<CalendarService>.Instance), _store, new DefaultLocationGeoProvider(),
            NullLogger<TimeTriggerService>.Instance, new InlineTriggerDispatcher(), active);
        _nodes.Add(node);
        return node;
    }

    private IDisposable Register(TimeTriggerService node, TriggerSpec spec, MissedPolicy missed) => node.Register("owner", "key", spec, missed, (fired, _) =>
    {
        _fired.Add(fired);
        return ValueTask.CompletedTask;
    });

    private sealed class Owner(ITimeTriggerService node, List<TriggerFired> fired) : ITriggerOwner
    {
        public ITimeTriggerService Node { get; set; } = node;

        private DateTimeOffset? _registered;

        string ITriggerOwner.Owner => "owner";

        public int Asked { get; private set; }

        public DateTimeOffset? At { get; set; }

        public Task RegisterTriggersAsync(CancellationToken ct)
        {
            Asked++;
            if (At is { } at && _registered != at)
            {
                _registered = at;
                Node.Register("owner", "key", new TriggerSpec.At(at), MissedPolicy.FireOnce, (f, _) =>
                {
                    fired.Add(f);
                    return ValueTask.CompletedTask;
                });
            }

            return Task.CompletedTask;
        }
    }

    private sealed class BrokenOwner : ITriggerOwner
    {
        public string Owner => "broken";

        public Task RegisterTriggersAsync(CancellationToken ct) => throw new InvalidOperationException("no database");
    }

    private sealed class Gate : ILeaseGate, IDisposable
    {
        private readonly SemaphoreSlim _granted = new(0);
        private CancellationTokenSource _lost = new();

        public bool Waiting { get; private set; }

        public void Grant() => _granted.Release();

        public void Lose()
        {
            var lost = _lost;
            _lost = new CancellationTokenSource();
            lost.Cancel();
        }

        public async ValueTask<CancellationToken> WaitUntilHeldAsync(string lease, CancellationToken ct)
        {
            lease.ShouldBe("scheduler");
            Waiting = true;
            await _granted.WaitAsync(ct);
            Waiting = false;
            return _lost.Token;
        }

        public void Dispose()
        {
            _granted.Dispose();
            _lost.Dispose();
        }
    }
}
