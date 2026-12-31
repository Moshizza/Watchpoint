using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NodaTime;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Scheduling.Internal;
using Xunit;

namespace Watchpoint.Scheduling.Tests;

/// <summary>The clock of the machine is set back or ahead (spec SCH §5, #946).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCH")]
public sealed class TriggerClockTests : IDisposable
{
    private static readonly DateTimeOffset _start = new(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = TestTime.CreateProvider(_start);
    private readonly InMemoryTriggerStateStore _store = new();
    private readonly CalendarService _calendars = new(NullLogger<CalendarService>.Instance);
    private readonly List<TimeTriggerService> _nodes = [];
    private readonly List<DateTimeOffset> _fired = [];

    private readonly CalendarId _shifts = CalendarId.New();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _nodes.ForEach(n => n.Dispose());

    public static TheoryData<string> Kinds => ["at", "cron", "calendar", "every", "sun"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task SCH_U_049_The_clock_goes_back_and_no_planned_time_fires_twice(string kind)
    {
        var spec = SpecOf(kind);
        var node = Node();
        Register(node, spec);
        Pass(TimeSpan.FromHours(12));
        var before = _fired.ToList();
        before.ShouldNotBeEmpty();

        // On the same node, that notices it, and after a restart that comes before the hours are over.
        _time.AdjustTime(_start.AddMinutes(20));
        Pass(TimeSpan.FromHours(3));
        _fired.ShouldBe(before, "the hours that come again fire nothing");
        var next = Node(active: false);
        Register(next, spec);
        node.Dispose();
        await next.ActivateAsync(CancellationToken.None);
        Pass(TimeSpan.FromHours(8));
        _fired.ShouldBe(before, "nor on the node that takes over");

        // A second time, and on to the next day: what never fired comes.
        _time.AdjustTime(_start.AddMinutes(20));
        Pass(TimeSpan.FromHours(36));
        _fired.ShouldBeUnique();
        _fired.ShouldBeInOrder();
        (_fired.Count > before.Count).ShouldBe(kind != "at");
    }

    [Fact]
    public void SCH_U_050_A_clock_that_was_a_year_ahead_for_minutes_silences_nothing_afterwards()
    {
        var hourly = new TriggerSpec.Cron("30 * * * *", "UTC");
        var node = Node();
        Register(node, hourly, MissedPolicy.FireLast);
        Pass(TimeSpan.FromMinutes(45));
        _time.AdjustTime(_start.AddYears(1));
        Pass(TimeSpan.FromMinutes(45));
        _time.AdjustTime(_start.AddMinutes(89));
        _fired.Clear();

        Pass(TimeSpan.FromHours(3));
        _fired.ShouldBe([_start.AddMinutes(90), _start.AddMinutes(150), _start.AddMinutes(210)], "at half past, as planned");

        // The state is the same after a restart.
        node.Dispose();
        _time.AdjustTime(_start.AddMinutes(200));
        Register(Node(), hourly, MissedPolicy.FireLast);
        _fired.Clear();
        Pass(TimeSpan.FromHours(2));
        _fired.ShouldBe([_start.AddMinutes(270)]);
    }

    [Fact]
    public void SCH_U_063_The_hour_that_comes_twice_in_autumn_is_no_clock_that_goes_back()
    {
        // In Paris 03:00 becomes 02:00 at 01:00 UTC.
        var midnight = new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.Zero);
        _time.Advance(midnight.AddMinutes(-1) - _time.GetUtcNow());
        var node = Node();
        Register(node, new TriggerSpec.Cron("*/30 * * * *", "Europe/Paris"));
        List<DateTimeOffset> daily = [];
        node.Register("owner", "daily", new TriggerSpec.Cron("30 2 * * *", "Europe/Paris"), MissedPolicy.FireOnce, (fired, _) =>
        {
            daily.Add(fired.ScheduledAt);
            return ValueTask.CompletedTask;
        });

        Pass(TimeSpan.FromHours(3));

        _fired.ShouldBe([.. Enumerable.Range(0, 6).Select(i => midnight.AddMinutes(30 * i))], "an interval goes on through both hours");
        daily.ShouldBe([midnight.AddMinutes(30)], "a fixed time fires once, the first time");
    }

    [Theory]
    [InlineData("cron", false)]
    [InlineData("cron", true)]
    [InlineData("calendar", false)]
    [InlineData("calendar", true)]
    public async Task SCH_U_064_Times_that_fired_for_another_definition_silence_no_new_one(string kind, bool restart)
    {
        TriggerSpec Hourly(int minute)
        {
            if (kind == "cron")
            {
                return new TriggerSpec.Cron($"{minute} * * * *", "UTC");
            }

            _calendars.Upsert(new Calendar(_shifts, "shifts", LocalizedName.Of("Shifts"), "UTC", Enum.GetValues<IsoDayOfWeek>().Where(d => d != IsoDayOfWeek.None).ToDictionary(d => d,
                IReadOnlyList<TimeRange> (_) => [.. Enumerable.Range(8, 8).Select(h => new TimeRange(new LocalTime(h, minute), new LocalTime(h, minute + 10)))]), [], [], null, null, minute))
                .IsSuccess.ShouldBeTrue();
            return new TriggerSpec.CalendarEdge("shifts", EdgeKind.Start);
        }

        var node = Node();
        Register(node, Hourly(5));
        Pass(TimeSpan.FromHours(4));
        _fired.ShouldBe([.. Enumerable.Range(0, 4).Select(h => _start.AddHours(h).AddMinutes(5))]);
        _fired.Clear();

        // The clock goes back, and somebody plans other times.
        _time.AdjustTime(_start.AddMinutes(20));
        var changed = Hourly(35);
        if (restart)
        {
            node.Dispose();
            node = Node(active: false);
        }

        Register(node, changed);
        await node.ActivateAsync(CancellationToken.None);
        Pass(TimeSpan.FromHours(4));
        _fired.ShouldBe([.. Enumerable.Range(0, 4).Select(h => _start.AddHours(h).AddMinutes(35))]);
    }

    [Fact]
    public void SCH_U_065_The_last_time_that_fired_does_not_fire_again_for_another_definition()
    {
        var node = Node();
        Register(node, new TriggerSpec.Cron("0 * * * *", "UTC"));
        Pass(TimeSpan.FromMinutes(185));
        _time.AdjustTime(_start.AddMinutes(150));
        _fired.Clear();

        Register(node, new TriggerSpec.Cron("0,45 * * * *", "UTC"));
        Pass(TimeSpan.FromMinutes(100));
        _fired.ShouldBe([_start.AddMinutes(165), _start.AddMinutes(225), _start.AddMinutes(240)], "11:00 is over");
    }

    [Fact]
    public void SCH_U_066_A_small_correction_of_the_clock_repeats_and_loses_nothing()
    {
        Register(Node(), new TriggerSpec.Cron("* * * * *", "UTC"));
        for (var i = 1; i <= 10; i++)
        {
            Pass(TimeSpan.FromMinutes(1));
            _time.AdjustTime(_time.GetUtcNow().AddSeconds(-40));
            _time.Advance(TimeSpan.FromSeconds(40));
        }

        _fired.ShouldBe([.. Enumerable.Range(1, 10).Select(i => _start.AddMinutes(i))]);
    }

    [Fact]
    public void SCH_U_067_The_oldest_ranges_become_one_but_never_over_a_time_still_to_come()
    {
        var times = FiredTimes.None;
        for (var day = 0; day < 40; day++)
        {
            times = times.With(_start.AddDays(day), _ => null, _start.AddDays(5));
        }

        times.Around(_start.AddHours(12)).ShouldNotBeNull("it is over");
        times.Ranges[0].To.ShouldBe(_start.AddDays(5));
        Enumerable.Range(5, 35).ShouldAllBe(d => times.Around(_start.AddDays(d).AddHours(12)) == null);
        Enumerable.Range(0, 40).ShouldAllBe(d => times.Around(_start.AddDays(d)) != null);
        times.With(_start.AddDays(40), _ => null, _start.AddDays(41)).Ranges.Count.ShouldBe(FiredTimes.MostRanges, "and later it is short again");
    }

    [Fact]
    public async Task SCH_U_070_The_mark_of_a_definition_is_the_same_on_every_node_and_in_every_version()
    {
        // Written out: a mark that comes out differently after an update would let go of what fired. Whoever changes one of these takes care of the rows that are there.
        var calendar = CalendarId.From(new Guid("0190aaaa-0000-7000-8000-000000000001"));
        var holidays = HolidaySetId.From(new Guid("0190aaaa-0000-7000-8000-000000000002"));
        _calendars.SiteTimeZone = "Africa/Casablanca";
        _calendars.UpsertHolidaySet(new HolidaySet(holidays, LocalizedName.Of("Holidays"), null, [], 3));
        _calendars.Upsert(new Calendar(calendar, "shifts", LocalizedName.Of("Shifts"), null, new Dictionary<IsoDayOfWeek, IReadOnlyList<TimeRange>>
        {
            [IsoDayOfWeek.Monday] = [new(new LocalTime(9, 0), new LocalTime(17, 0))],
        }, [], [new HolidaySetUse(holidays, ExceptionMode.Closed, null)], null, null, 7)).IsSuccess.ShouldBeTrue();
        (TriggerSpec Spec, string Mark)[] marks =
        [
            (new TriggerSpec.At(_start.AddHours(1)), "at 639032004000000000"),
            (new TriggerSpec.Cron("0 9 * * *", "Europe/Paris"), "cron 0 9 * * * Europe/Paris"),
            (new TriggerSpec.CalendarEdge("shifts", EdgeKind.Start), "calendar Start shifts 0190aaaa000070008000000000000001/7/Africa/Casablanca/0190aaaa000070008000000000000002:3"),
            (new TriggerSpec.Every(TimeSpan.FromHours(1), _start), "every 36000000000 639031968000000000"),
            (new TriggerSpec.Sun(SunEvent.Sunset, TimeSpan.FromMinutes(-10), null, new GeoPoint(33.5731, -7.5898, null)), "sun Sunset -6000000000  33.5731 -7.5898"),
        ];
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
        try
        {
            var node = Node();
            foreach (var (spec, mark) in marks)
            {
                node.Register("owner", mark, spec, MissedPolicy.FireOnce, (_, _) => ValueTask.CompletedTask);
            }

            Pass(TimeSpan.FromHours(12));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        foreach (var (_, mark) in marks)
        {
            (await _store.GetAsync("owner", mark, Ct)).ShouldNotBeNull().Definition.ShouldBe(mark);
        }
    }

    [Fact]
    public async Task SCH_U_068_A_row_from_before_counts_as_fired_up_to_its_time()
    {
        var spec = new TriggerSpec.Cron("0 * * * *", "UTC");

        // What the migration makes of it.
        await _store.SetAsync("owner", "key", new TriggerState(_start.AddHours(2), [new FiredRange(DateTimeOffset.MinValue, _start.AddHours(2))], ""), Ct);
        var node = Node(active: false);
        Register(node, spec);
        await node.ActivateAsync(CancellationToken.None);
        Pass(TimeSpan.FromHours(4));
        _fired.ShouldBe([_start.AddHours(3), _start.AddHours(4)], "the clock is two hours behind the row");
    }

    private TriggerSpec SpecOf(string kind)
    {
        _calendars.Upsert(new Calendar(CalendarId.New(), "office", LocalizedName.Of("Office"), "UTC",
            Enum.GetValues<IsoDayOfWeek>().Where(d => d != IsoDayOfWeek.None).ToDictionary(d => d, IReadOnlyList<TimeRange> (_) => [new(new LocalTime(9, 0), new LocalTime(17, 0))]),
            [], [], null, null, 1)).IsSuccess.ShouldBeTrue();
        return kind switch
        {
            "at" => new TriggerSpec.At(_start.AddHours(2)),
            "cron" => new TriggerSpec.Cron("*/30 * * * *", "Europe/Paris"),
            "calendar" => new TriggerSpec.CalendarEdge("office", EdgeKind.Both),
            "every" => new TriggerSpec.Every(TimeSpan.FromMinutes(40), _start.AddMinutes(-7)),
            _ => new TriggerSpec.Sun(SunEvent.Sunset, TimeSpan.Zero, null, new GeoPoint(33.5731, -7.5898, null)),
        };
    }

    /// <summary>Time passes, and each minute the node looks at the clock, as <see cref="SchedulerRunner"/> does.</summary>
    private void Pass(TimeSpan time)
    {
        for (var passed = TimeSpan.Zero; passed < time; passed += TimeSpan.FromMinutes(1))
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            foreach (var node in _nodes)
            {
                node.ProcessDue(_time.GetUtcNow());
            }
        }
    }

    private TimeTriggerService Node(bool active = true)
    {
        var node = new TimeTriggerService(_time, _calendars, _store, new DefaultLocationGeoProvider(), NullLogger<TimeTriggerService>.Instance, new InlineTriggerDispatcher(), active);
        _nodes.Add(node);
        return node;
    }

    private void Register(TimeTriggerService node, TriggerSpec spec, MissedPolicy missed = MissedPolicy.FireOnce) => node.Register("owner", "key", spec, missed, (fired, _) =>
    {
        _fired.Add(fired.ScheduledAt);
        return ValueTask.CompletedTask;
    });
}
