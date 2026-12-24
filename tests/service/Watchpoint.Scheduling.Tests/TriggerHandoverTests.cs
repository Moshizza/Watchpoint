using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Time;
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
        (await _store.GetLastFiredAsync("owner", "key", Ct)).ShouldBe(_start.AddMinutes(1));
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

    private TimeTriggerService Node(bool active = true)
    {
        var node = new TimeTriggerService(_time, new CalendarService(NullLogger<CalendarService>.Instance), _store, new DefaultLocationGeoProvider(),
            NullLogger<TimeTriggerService>.Instance, active: active);
        _nodes.Add(node);
        return node;
    }

    private IDisposable Register(TimeTriggerService node, TriggerSpec spec, MissedPolicy missed) => node.Register("owner", "key", spec, missed, (fired, _) =>
    {
        _fired.Add(fired);
        return ValueTask.CompletedTask;
    });

    private sealed class Owner(TimeTriggerService node, List<TriggerFired> fired) : ITriggerOwner
    {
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
                node.Register("owner", "key", new TriggerSpec.At(at), MissedPolicy.FireOnce, (f, _) =>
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
