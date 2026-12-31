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
