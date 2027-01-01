using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Internal.Validation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>The time of the licence (spec LIC §7.6) against a true time that the system clock differs from.</summary>
public sealed class LicenceClockTests
{
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);
    private readonly FakeTimeProvider _true = TestTime.CreateProvider();
    private readonly NodeClock _system;
    private readonly FakeMachine _machine;
    private LicenceClock _clock;

    public LicenceClockTests()
    {
        _system = new NodeClock(_true);
        _machine = new FakeMachine(_true);
        _clock = new LicenceClock(_system, _machine);
        _clock.Start(null, null);
    }

    private DateTimeOffset True => _true.GetUtcNow();

    // The service stops and starts; the machine as well when it was off.
    private void Start(TimeSpan stopped, bool off, DateTimeOffset? seen = null, TimeSpan running = default)
    {
        var kept = _clock.Keep();
        _true.Advance(stopped);
        if (off)
        {
            _machine.Start();
            _true.Advance(running);
        }

        _clock = new LicenceClock(_system, _machine);
        _clock.Start(seen ?? kept.Licence, kept);
    }

    private void Near(DateTimeOffset expected, TimeSpan? by = null) => (_clock.Now - expected).Duration().ShouldBeLessThanOrEqualTo(by ?? LicenceClock.Usual);

    [Fact]
    public void LIC_U_167_A_clock_that_is_set_back_again_and_again_stops_nothing()
    {
        // Back to the same time every hour, and in small steps that are usual corrections.
        foreach (var (every, back) in new[] { (_hour, _hour), (TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(4)) })
        {
            var start = _clock.Now;
            var begun = True;
            for (var i = 0; i < 1000; i++)
            {
                _true.Advance(every);
                _system.Ahead -= back;
                _clock.Now.ShouldBeGreaterThan(start);
            }

            (_clock.Now - start).ShouldBeGreaterThan((True - begun) * 0.98);
            _clock.Behind.ShouldNotBeNull();
        }
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(5)]
    [InlineData(90 * 24)]
    public void LIC_U_187_A_start_that_the_system_does_not_count_is_no_change_of_the_clock(double off)
    {
        _machine.Certain = false;
        _true.Advance(_hour);

        // Off, and then running for longer than before when the service looks.
        Start(TimeSpan.FromHours(off), off: true, running: 2 * _hour);

        if (off < 24)
        {
            _clock.TakeChange().ShouldBeNull();
            _clock.Ahead.ShouldBeNull();
        }
        else
        {
            // After a long pause nobody knows, and that is what is said.
            _clock.TakeChange()!.AtStart.ShouldBeTrue();
        }

        _true.Advance(25 * _hour);
        Near(True);
        _clock.Ahead.ShouldBeNull();
    }

    [Fact]
    public void LIC_U_187_A_restart_of_the_service_alone_is_still_measured_there()
    {
        _machine.Certain = false;
        _true.Advance(_hour);

        Start(30 * _hour, off: false);

        Near(True);
        _clock.TakeChange().ShouldBeNull();
        _clock.TakeLeap().ShouldBe(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(400)]
    public void LIC_U_168_A_clock_that_is_ahead_and_put_right_within_a_day_leaves_no_trace(int days)
    {
        foreach (var restart in new[] { false, true })
        {
            _true.Advance(_hour);
            _system.Ahead = days * _day;
            Near(True);
            _clock.Ahead!.Value.By.ShouldBe(days * _day);
            _true.Advance(23 * _hour);
            if (restart)
            {
                Start(TimeSpan.FromMinutes(4), off: true);
            }

            Near(True);
            _system.Ahead = TimeSpan.Zero;
            Near(True);
            (_clock.Ahead, _clock.Behind).ShouldBe((null, null));
            _true.Advance(30 * _hour);
            _clock.Now.ShouldBe(True);
        }
    }

    [Fact]
    public void LIC_U_168_A_clock_that_is_ahead_counts_after_a_day_of_running_and_not_while_the_server_is_off()
    {
        _system.Ahead = 10 * _day;
        Near(True);
        _true.Advance(23 * _hour);
        Start(5 * _day, off: true);

        // The five days are seen as another step, which begins its own day.
        Near(True - (5 * _day));
        _true.Advance(2 * _hour);
        Near(True + (5 * _day));
        _true.Advance(23 * _hour);
        _clock.Now.ShouldBe(_system.GetUtcNow());
    }

    [Fact]
    public void LIC_U_169_A_flat_battery_changes_nothing_and_nothing_is_ahead_when_the_clock_is_right_again()
    {
        _system.Ahead = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero) - True;
        Start(3 * _hour, off: true);
        Near(True - (3 * _hour));
        _clock.Behind.ShouldNotBeNull();

        _true.Advance(_hour);
        _system.Ahead = TimeSpan.Zero;

        // The three hours that the server was off are all there is to learn.
        _clock.Behind.ShouldBeNull();
        Near(True - (3 * _hour));
        _true.Advance(25 * _hour);
        _clock.Now.ShouldBe(True);
    }

    [Fact]
    public void LIC_U_170_A_server_that_is_off_every_night_is_told_nothing_and_its_licence_has_the_right_time()
    {
        for (var day = 0; day < 100; day++)
        {
            for (var hour = 0; hour < 10; hour++)
            {
                _true.Advance(_hour);
                _clock.Ahead.ShouldBeNull();
                _clock.TakeChange().ShouldBeNull();
            }

            Start(14 * _hour, off: true);
            Near(True, by: 3 * 14 * _hour);
        }
    }

    [Fact]
    public void LIC_U_171_A_restart_of_the_service_alone_hides_no_change_of_the_clock()
    {
        foreach (var by in new[] { 3 * _day, -2 * _day })
        {
            _true.Advance(2 * _hour);
            _clock.TakeChange();
            _system.Ahead += by;
            Start(_hour, off: false);

            var change = _clock.TakeChange().ShouldNotBeNull();
            (change.By, change.AtStart).ShouldBe((by, false));
            Near(True);
        }

        // Without a word from the system which start of the machine it is, the time away is not known.
        _machine.Known = false;
        _system.Ahead = TimeSpan.Zero;
        Start(_hour, off: false);
        _true.Advance(2 * _hour);
        _clock.TakeChange();
        _true.Advance(2 * _hour);
        Start(2 * _day, off: false);
        _clock.TakeChange().ShouldNotBeNull().AtStart.ShouldBeTrue();
    }

    [Fact]
    public void LIC_U_172_A_change_is_told_once_and_many_are_told_together_once_an_hour()
    {
        var told = new List<Contracts.SystemClockChange>();
        for (var minute = 0; minute < 180; minute++)
        {
            _system.Ahead = minute % 2 * _day;
            _true.Advance(TimeSpan.FromMinutes(1));
            if (_clock.TakeChange() is { } change)
            {
                told.Add(change);
            }
        }

        told.Count.ShouldBe(3);
        told.Sum(c => c.More).ShouldBeInRange(100, 180);

        // What could not be told is not lost, also over a restart.
        _system.Ahead = 50 * _day;
        _true.Advance(2 * _hour);
        var lost = _clock.TakeChange().ShouldNotBeNull();
        _clock.GiveBack(lost);
        Start(TimeSpan.FromMinutes(1), off: false);
        _clock.TakeChange().ShouldBe(lost);
        _clock.TakeChange().ShouldBeNull();
    }

    [Fact]
    public void LIC_U_173_What_another_node_or_the_portal_proves_counts_at_once()
    {
        // The others ran while this node was off.
        Start(60 * _day, off: true, seen: True.AddDays(60) - TimeSpan.FromMinutes(8));
        Near(True, by: TimeSpan.FromMinutes(8));
        (_clock.Ahead, _clock.TakeChange()).ShouldBe((null, null));
        _clock.TakeLeap().ShouldBeGreaterThan(59 * _day);

        // The portal compared the clock.
        Start(60 * _day, off: true);
        _clock.Ahead.ShouldNotBeNull();
        _clock.Confirm();
        (_clock.Now, _clock.Ahead).ShouldBe((True, null));
        _clock.TakeLeap().ShouldBe(60 * _day, TimeSpan.FromMinutes(8));

        // A licence issued meanwhile.
        Start(60 * _day, off: true);
        _clock.Learn(True - (3 * _day));
        _clock.Now.ShouldBe(True - (3 * _day));
        _clock.Ahead!.Value.By.ShouldBe(3 * _day, LicenceClock.Usual);
        _clock.Learn(True - (30 * _day));
        _clock.Now.ShouldBe(True - (3 * _day));
    }

    [Fact]
    public void LIC_U_174_Usual_corrections_drift_and_summer_time_are_no_change()
    {
        foreach (var seconds in new[] { 1, -2, 250, -240, 30 })
        {
            _true.Advance(6 * _hour);
            _system.Ahead += TimeSpan.FromSeconds(seconds);
            Near(_system.GetUtcNow());
            (_clock.Ahead, _clock.Behind, _clock.TakeChange()).ShouldBe((null, null, null));
        }

        // A month without a look, with a clock that is twenty minutes fast by then. Summer time does not touch UTC.
        _system.Ahead += TimeSpan.FromMinutes(20);
        _true.Advance(30 * _day);
        _clock.Now.ShouldBe(_system.GetUtcNow());
        _clock.TakeChange().ShouldBeNull();
    }

    [Fact]
    public void LIC_U_175_A_clock_that_was_a_little_ahead_and_is_corrected_meets_the_time_of_the_licence_again_within_days()
    {
        _system.Ahead = TimeSpan.FromMinutes(40);
        _clock.Keep();
        _true.Advance(25 * _hour);
        _clock.Now.ShouldBe(_system.GetUtcNow());
        _system.Ahead = TimeSpan.Zero;
        _clock.Behind.ShouldNotBeNull();

        for (var hour = 0; hour < 72; hour++)
        {
            _true.Advance(_hour);
            _ = _clock.Now;
        }

        _clock.Behind.ShouldBeNull();
    }
}
