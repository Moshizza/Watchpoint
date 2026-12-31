using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Scheduling.Internal;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Scheduling.Tests;

/// <summary>Where the callbacks of the triggers run (spec SCH §5, #946).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCH")]
public sealed class TriggerLaneTests
{
    private static readonly DateTimeOffset _start = new(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = TestTime.CreateProvider(_start);
    private readonly InMemoryTriggerStateStore _store = new();

    private static readonly TriggerSpec _fives = new TriggerSpec.Cron("*/5 * * * *", "UTC");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SCH_U_051_A_callback_that_blocks_holds_up_neither_the_timer_nor_the_others()
    {
        using var node = Node(new PoolTriggerDispatcher());
        using var go = new ManualResetEventSlim();
        var other = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var at = new TriggerSpec.At(_start.AddMinutes(1));
        node.Register("owner", "blocks", at, MissedPolicy.FireOnce, (_, _) =>
        {
            go.Wait(Ct);
            return ValueTask.CompletedTask;
        });
        node.Register("owner", "other", at, MissedPolicy.FireOnce, (_, _) =>
        {
            other.TrySetResult();
            return ValueTask.CompletedTask;
        });

        var timer = Task.Run(() => _time.Advance(TimeSpan.FromMinutes(1)), Ct);
        try
        {
            await other.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await timer.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }
        finally
        {
            go.Set();
        }
    }

    [Fact]
    public async Task SCH_U_052_The_callbacks_of_one_trigger_run_in_order_and_one_that_hangs_is_given_up()
    {
        using var node = Node(new InlineTriggerDispatcher());
        List<string> ran = [];
        List<TaskCompletionSource> open = [];
        node.Register("owner", "minutes", new TriggerSpec.Cron("* * * * *", "UTC"), MissedPolicy.FireOnce, async (fired, ct) =>
        {
            ran.Add(fired.ScheduledAt.ToString("mm", CultureInfo.InvariantCulture));
            var end = new TaskCompletionSource();
            open.Add(end);
            await end.Task;
        });
        node.Register("owner", "other", new TriggerSpec.Cron("*/5 * * * *", "UTC"), MissedPolicy.Skip, (_, _) =>
        {
            ran.Add("other");
            return ValueTask.CompletedTask;
        });

        Minutes(2);
        ran.ShouldBe(["01"], "the second waits for the first");
        open[0].SetResult();
        ran.ShouldBe(["01", "02"]);

        // It never ends, whatever its token says: after ten minutes it counts as failed, and the next one follows. It is tried again behind those that wait.
        Minutes(3);
        ran.ShouldBe(["01", "02", "other"], "the other trigger does not wait");
        await PassUntilAsync(() => open.Count == 3);
        ran.Where(r => r != "other").ShouldBe(["01", "02", "03"]);
        Minutes(1);
        for (var next = 2; ran[^1] != "02"; next++)
        {
            var count = open.Count;
            open[next].SetResult();
            await PassUntilAsync(() => open.Count > count);
        }

        List<string> order = [.. ran.Where(r => r != "other").Skip(1)];
        order.ShouldBe(["02", .. Enumerable.Range(3, order.Count - 2).Select(m => m.ToString("00", CultureInfo.InvariantCulture)), "02"]);
    }

    [Theory]
    [InlineData(MissedPolicy.FireOnce, 1)]
    [InlineData(MissedPolicy.Skip, 0)]
    public async Task SCH_U_053_What_a_full_queue_refuses_comes_later_unless_it_may_be_missed(MissedPolicy missed, int expected)
    {
        var queue = new FullQueue();
        using var node = Node(queue);
        var ran = 0;
        node.Register("owner", "key", new TriggerSpec.At(_start.AddMinutes(1)), missed, (_, _) =>
        {
            ran++;
            return ValueTask.CompletedTask;
        });

        Minutes(1);
        (queue.Refused, ran).ShouldBe((1, 0));
        (await _store.GetAsync("owner", "key", Ct)).ShouldBeNull("nothing was done");
        await PassUntilAsync(() => queue.Refused >= 3);
        queue.Full = false;
        await Eventually.UntilAsync(async () =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return await _store.GetAsync("owner", "key", Ct) is not null;
        }, because: "it is handled", ct: Ct);
        ran.ShouldBe(expected);
    }

    [Fact]
    public async Task SCH_U_054_The_stop_begins_nothing_lets_what_runs_end_and_cuts_what_does_not()
    {
        var queue = new HeldQueue();
        using var node = Node(queue);
        var stop = new TriggersOutsideWork(node, _time);
        var end = new TaskCompletionSource();
        List<string> ran = [];
        node.Register("ends", "key", new TriggerSpec.At(_start.AddMinutes(1)), MissedPolicy.FireOnce, async (_, _) =>
        {
            ran.Add("ends");
            await end.Task;
        });
        node.Register("hangs", "key", new TriggerSpec.At(_start.AddMinutes(1)), MissedPolicy.FireOnce, async (_, ct) =>
        {
            ran.Add("hangs");
            await Task.Delay(Timeout.InfiniteTimeSpan, _time, ct);
        });
        node.Register("queued", "key", new TriggerSpec.At(_start.AddMinutes(1)), MissedPolicy.FireOnce, (_, _) =>
        {
            ran.Add("queued");
            return ValueTask.CompletedTask;
        });
        Minutes(1);
        queue.Run("ends");
        queue.Run("hangs");

        stop.BeginNothing();
        queue.Run("queued");
        var finish = stop.FinishAsync(Ct);
        end.SetResult();
        finish.IsCompleted.ShouldBeFalse("one still runs");
        _time.Advance(TriggersOutsideWork.Patience);
        await finish.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        ran.ShouldBe(["ends", "hangs"]);
        (await _store.GetAsync("ends", "key", Ct)).ShouldNotBeNull();
        (await _store.GetAsync("hangs", "key", Ct)).ShouldBeNull("the next start fires it again");
        (await _store.GetAsync("queued", "key", Ct)).ShouldBeNull();
        await node.ActivateAsync(CancellationToken.None);
        Minutes(5);
        ran.Count.ShouldBe(2, "a node that stops fires nothing any more");
    }

    [Fact]
    public async Task SCH_U_055_The_same_trigger_registered_again_does_not_repeat_what_runs()
    {
        using var node = Node(new InlineTriggerDispatcher());
        var end = new TaskCompletionSource();
        var ran = 0;
        var spec = new TriggerSpec.Cron("*/5 * * * *", "UTC");
        Func<TriggerFired, CancellationToken, ValueTask> callback = async (_, _) =>
        {
            ran++;
            await end.Task;
        };
        var first = node.Register("owner", "key", spec, MissedPolicy.FireOnce, callback);
        Minutes(5);
        node.Register("owner", "key", spec, MissedPolicy.FireOnce, callback);
        first.Dispose();
        ran.ShouldBe(1, "replaced");

        var second = node.Register("owner", "key", spec, MissedPolicy.FireOnce, callback);
        second.Dispose();
        node.Register("owner", "key", spec, MissedPolicy.FireOnce, callback);
        ran.ShouldBe(1, "taken back and registered again");

        end.SetResult();
        (await _store.GetAsync("owner", "key", Ct))!.Fired.ShouldHaveSingleItem().To.ShouldBe(_start.AddMinutes(5));
        Minutes(5);
        ran.ShouldBe(2);
    }

    [Fact]
    public async Task SCH_U_056_A_node_that_takes_over_fires_nothing_before_it_has_read_what_was_fired()
    {
        var store = new SlowStore(_store);
        await _store.SetAsync("owner", "key", new TriggerState(_start.AddMinutes(1), [new FiredRange(_start.AddMinutes(1), _start.AddMinutes(1))], ""), Ct);
        using var node = new TimeTriggerService(_time, new CalendarService(NullLogger<CalendarService>.Instance), store,
            new DefaultLocationGeoProvider(), NullLogger<TimeTriggerService>.Instance, new InlineTriggerDispatcher());
        List<DateTimeOffset> fired = [];
        node.Register("owner", "key", new TriggerSpec.Cron("* * * * *", "UTC"), MissedPolicy.FireOnce, (f, _) =>
        {
            fired.Add(f.ScheduledAt);
            return ValueTask.CompletedTask;
        });

        // The clock of the node before was a minute ahead.
        Minutes(2);
        fired.ShouldBeEmpty();
        store.Answer.SetResult();
        fired.ShouldBe([_start.AddMinutes(2)]);
    }

    [Fact]
    public void SCH_U_057_More_than_a_hundred_waiting_are_not_kept()
    {
        using var logs = new LogCollector();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        using var node = new TimeTriggerService(_time, new CalendarService(NullLogger<CalendarService>.Instance), _store, new DefaultLocationGeoProvider(),
            factory.CreateLogger<TimeTriggerService>(), new InlineTriggerDispatcher());
        var ends = new Dictionary<string, TaskCompletionSource> { ["last"] = new(), ["skip"] = new(), ["once"] = new() };
        List<TriggerFired> ran = [];
        foreach (var (key, missed) in new[] { ("last", MissedPolicy.FireLast), ("skip", MissedPolicy.Skip), ("once", MissedPolicy.FireOnce) })
        {
            node.Register("owner", key, new TriggerSpec.Cron("* * * * *", "UTC"), missed, async (fired, _) =>
            {
                ran.Add(fired);
                await ends[key].Task;
            });
        }

        // The clock stands still for the limit of ten minutes, so that it does not end them.
        for (var minute = 1; minute <= 150; minute++)
        {
            node.ProcessDue(_start.AddMinutes(minute));
        }

        ran.Count.ShouldBe(3);
        logs.WithEventId(2361).Count().ShouldBe(49);
        ends["last"].SetResult();
        ends["skip"].SetResult();
        ran.Count(f => f.Key == "skip").ShouldBe(101);
        ends["once"].SetResult();
        ran.Count(f => f.Key == "once").ShouldBe(150, "none of these may be missed");
        var last = ran.Last(f => f.Key == "last");
        (last.ScheduledAt, last.LeftOut, last.LeftOutSince).ShouldBe((_start.AddMinutes(150), 49, _start.AddMinutes(101)));
    }

    [Theory]
    [InlineData(MissedPolicy.FireOnce)]
    [InlineData(MissedPolicy.FireLast)]
    public async Task SCH_U_071_A_time_that_always_fails_keeps_no_later_one_from_running(MissedPolicy missed)
    {
        using var node = Node(new InlineTriggerDispatcher());
        var (first, tries) = (_start.AddMinutes(5), 0);
        List<TriggerFired> ran = [];
        node.Register("owner", "key", _fives, missed, (fired, _) =>
        {
            if (fired.ScheduledAt == first)
            {
                tries++;
                throw new InvalidOperationException("always");
            }

            ran.Add(fired);
            return ValueTask.CompletedTask;
        });

        Minutes(5);
        tries.ShouldBe(1);
        await PassUntilAsync(() => tries == 2);
        await PassUntilAsync(() => ran.Count == 3);

        ran.Select(f => f.ScheduledAt).ShouldBe([first.AddMinutes(5), first.AddMinutes(10), first.AddMinutes(15)]);
        ran.ShouldAllBe(f => f.FiredAt == f.ScheduledAt, "none waited");
        var state = (await _store.GetAsync("owner", "key", Ct)).ShouldNotBeNull();
        if (missed == MissedPolicy.FireOnce)
        {
            ran.ShouldAllBe(f => f.LeftOut == 0);
            state.HandledUpTo.ShouldBeLessThan(first, "it is still open");
            var before = tries;
            await PassUntilAsync(() => tries > before);
            return;
        }

        (ran[0].LeftOut, ran[0].LeftOutSince, ran[1].LeftOut).ShouldBe((1, first, 0), "the next one took it over");
        state.HandledUpTo.ShouldBe(first.AddMinutes(15));
        var ended = tries;
        Minutes(4);
        tries.ShouldBe(ended, "so it is not tried again");
    }

    [Fact]
    public async Task SCH_U_072_A_restart_fires_again_each_time_that_is_still_open_and_no_other()
    {
        // Every second one fails: more gaps than ranges are kept.
        var broken = true;
        List<TriggerFired> ran = [];
        ValueTask Callback(TriggerFired fired, CancellationToken ct)
        {
            if (broken && fired.ScheduledAt.Minute % 10 == 5)
            {
                throw new InvalidOperationException("broken");
            }

            ran.Add(fired);
            return ValueTask.CompletedTask;
        }

        var node = Node(new InlineTriggerDispatcher());
        node.Register("owner", "key", _fives, MissedPolicy.FireOnce, Callback);
        Minutes(400);
        await Eventually.UntilAsync(() => ran.Count == 40, because: "the others run", ct: Ct);
        node.Dispose();
        ran.Clear();
        broken = false;
        Minutes(12);

        using var next = Node(new InlineTriggerDispatcher());
        next.Register("owner", "key", _fives, MissedPolicy.FireOnce, Callback);
        await Eventually.UntilAsync(() => ran.Count >= 41, because: "all are asked for", ct: Ct);
        ran.Take(40).Select(f => (f.ScheduledAt, f.CatchUp)).ShouldBe([.. Enumerable.Range(0, 40).Select(i => (_start.AddMinutes((10 * i) + 5), false))], "as if it had not failed");
        (ran[40].ScheduledAt, ran[40].CatchUp, ran.Count).ShouldBe((_start.AddMinutes(405), true, 41), "one for all that no node fired");
        (await _store.GetAsync("owner", "key", Ct))!.HandledUpTo.ShouldBe(_time.GetUtcNow());
    }

    [Fact]
    public async Task SCH_U_073_A_database_that_is_away_for_two_hours_costs_nothing()
    {
        var store = new AwayStore(_store);
        using var node = new TimeTriggerService(_time, new CalendarService(NullLogger<CalendarService>.Instance), store,
            new DefaultLocationGeoProvider(), NullLogger<TimeTriggerService>.Instance, new InlineTriggerDispatcher());
        List<DateTimeOffset> ran = [];
        node.Register("owner", "key", _fives, MissedPolicy.FireOnce, (fired, _) =>
        {
            store.Check();
            ran.Add(fired.ScheduledAt);
            return ValueTask.CompletedTask;
        });
        Minutes(5);
        store.Away = true;
        Minutes(120);
        ran.Count.ShouldBe(1);

        store.Away = false;
        await PassUntilAsync(() => ran.Count >= 25);
        ran.Order().Take(25).ShouldBe([.. Enumerable.Range(1, 25).Select(i => _start.AddMinutes(5 * i))]);
        ran.ShouldBeUnique();
    }

    [Fact]
    public async Task SCH_U_074_One_call_for_all_that_were_missed_stays_one_after_another_restart()
    {
        await _store.SetAsync("owner", "key", new TriggerState(_start, [], ""), Ct);
        _time.Advance(TimeSpan.FromMinutes(62));
        List<TriggerFired> ran = [];
        var broken = true;
        ValueTask Callback(TriggerFired fired, CancellationToken ct)
        {
            if (broken && fired.CatchUp)
            {
                throw new InvalidOperationException("broken");
            }

            ran.Add(fired);
            return ValueTask.CompletedTask;
        }

        var node = Node(new InlineTriggerDispatcher());
        node.Register("owner", "key", _fives, MissedPolicy.FireOnce, Callback);
        Minutes(4);
        ran.ShouldHaveSingleItem().ScheduledAt.ShouldBe(_start.AddMinutes(65));
        node.Dispose();
        ran.Clear();
        broken = false;

        using var next = Node(new InlineTriggerDispatcher());
        next.Register("owner", "key", _fives, MissedPolicy.FireOnce, Callback);
        ran.ShouldHaveSingleItem().ScheduledAt.ShouldBe(_start.AddMinutes(60), "the last of them, not all twelve");
    }

    private TimeTriggerService Node(ITriggerDispatcher dispatcher) => new(_time, new CalendarService(NullLogger<CalendarService>.Instance), _store,
        new DefaultLocationGeoProvider(), NullLogger<TimeTriggerService>.Instance, dispatcher);

    private void Minutes(int count)
    {
        for (var minute = 0; minute < count; minute++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
        }
    }

    private Task PassUntilAsync(Func<bool> done) => Eventually.UntilAsync(() =>
    {
        if (done())
        {
            return true;
        }

        _time.Advance(TimeSpan.FromMinutes(1));
        return done();
    }, because: "it comes when time passes", ct: Ct);

    private sealed class FullQueue : ITriggerDispatcher
    {
        public bool Full { get; set; } = true;

        public int Refused { get; private set; }

        public bool TryDispatch(string owner, Func<Task> work)
        {
            if (Full)
            {
                Refused++;
                return false;
            }

            _ = work();
            return true;
        }
    }

    /// <summary>Takes the work; the test runs it.</summary>
    private sealed class HeldQueue : ITriggerDispatcher
    {
        private readonly Dictionary<string, Func<Task>> _work = [];

        public bool TryDispatch(string owner, Func<Task> work)
        {
            _work[owner] = work;
            return true;
        }

        public void Run(string owner) => _ = _work[owner]();
    }

    private sealed class SlowStore(ITriggerStateStore inner) : ITriggerStateStore
    {
        public TaskCompletionSource Answer { get; } = new();

        public async ValueTask<TriggerState?> GetAsync(string owner, string key, CancellationToken ct)
        {
            await Answer.Task;
            return await inner.GetAsync(owner, key, ct);
        }

        public ValueTask SetAsync(string owner, string key, TriggerState state, CancellationToken ct) => inner.SetAsync(owner, key, state, ct);
    }

    private sealed class AwayStore(ITriggerStateStore inner) : ITriggerStateStore
    {
        public bool Away { get; set; }

        public void Check()
        {
            if (Away)
            {
                throw new InvalidOperationException("The database does not answer.");
            }
        }

        public ValueTask<TriggerState?> GetAsync(string owner, string key, CancellationToken ct)
        {
            Check();
            return inner.GetAsync(owner, key, ct);
        }

        public ValueTask SetAsync(string owner, string key, TriggerState state, CancellationToken ct)
        {
            Check();
            return inner.SetAsync(owner, key, state, ct);
        }
    }
}
