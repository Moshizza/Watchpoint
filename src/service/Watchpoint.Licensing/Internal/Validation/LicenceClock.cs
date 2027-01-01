using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>How far the system clock went forward without a proof, and how long it has held since.</summary>
/// <param name="By">By how much.</param>
/// <param name="Held">How long the node has run since.</param>
/// <param name="Shown">Whether it is told: it happened while the machine ran, or is longer than a day.</param>
internal sealed record ForwardStep(TimeSpan By, TimeSpan Held, bool Shown);

/// <summary>What a node keeps of its clock between two runs.</summary>
/// <param name="Licence">The time of the licence.</param>
/// <param name="Wall">What the system clock said.</param>
/// <param name="Boot">The start of the machine it belongs to, when that is known.</param>
/// <param name="Uptime">How long the machine had been running.</param>
/// <param name="Steps">The steps forward that do not count yet.</param>
/// <param name="ToldAt">When, in the time of the licence, a change was last told.</param>
/// <param name="Untold">The change that is still to be told.</param>
internal sealed record ClockMemory(DateTimeOffset Licence, DateTimeOffset Wall, string? Boot, TimeSpan Uptime, List<ForwardStep> Steps, DateTimeOffset? ToldAt, SystemClockChange? Untold);

/// <summary>
/// The time of the licence (spec LIC §7.6): it never goes back. It goes on with the time the service measures itself, and follows the system clock
/// when that is later; a step forward of the system clock counts only after it has held for a day of running, or when somebody else proves it.
/// So a clock that is wrong in either direction and put right again changes nothing. No input or output: <see cref="LicenceRecords"/> keeps it.
/// </summary>
internal sealed class LicenceClock(TimeProvider time, IMachineRun machine)
{
    /// <summary>What a time service corrects, or a clock drifts, without being a change.</summary>
    public static readonly TimeSpan Usual = TimeSpan.FromMinutes(5);

    /// <summary>How long a step forward must hold before it counts.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromHours(24);

    /// <summary>At most one change is told in this time; further ones are told together with the next.</summary>
    public static readonly TimeSpan TellEvery = TimeSpan.FromHours(1);

    private static readonly TimeSpan _little = TimeSpan.FromHours(1);

    // A server is off for so long without anybody being told.
    private static readonly TimeSpan _pause = TimeSpan.FromDays(1);

    private const int MaxSteps = 16;

    // The own counter is taken a thousandth slow, so that its drift never overtakes a clock that is right, and a hundredth while it is a little
    // ahead of one that was corrected: the two meet again.
    private const double Counted = 0.999;
    private const double Waiting = 0.99;

    private readonly Lock _gate = new();
    private List<ForwardStep> _steps = [];
    private DateTimeOffset _licence;
    private DateTimeOffset _wall;
    private long _mark;
    private bool _started;
    private DateTimeOffset? _toldAt;
    private SystemClockChange? _untold;
    private TimeSpan _leap;

    /// <summary>Gets the time of the licence; before the start, the system clock.</summary>
    public DateTimeOffset Now
    {
        get
        {
            lock (_gate)
            {
                return Look() ? _licence : time.GetUtcNow();
            }
        }
    }

    /// <summary>Gets how far the system clock is behind the time of the licence, when that is no usual correction.</summary>
    public TimeSpan? Behind
    {
        get
        {
            lock (_gate)
            {
                return Look() && _licence - _wall > Usual ? _licence - _wall : null;
            }
        }
    }

    /// <summary>Gets the step forward that is told and does not count yet, and how long until it does.</summary>
    public (TimeSpan By, TimeSpan Left)? Ahead
    {
        get
        {
            lock (_gate)
            {
                Look();
                var shown = _steps.Where(s => s.Shown).ToList();
                return shown.Count == 0 ? null : (Sum(shown), Hold - shown.Min(s => s.Held));
            }
        }
    }

    /// <summary>Starts from what was kept, or from the system clock when nothing was.</summary>
    /// <param name="seen">The latest time of the licence that the records hold.</param>
    /// <param name="memory">What this node kept of its clock; none for a new node or an older version.</param>
    public void Start(DateTimeOffset? seen, ClockMemory? memory)
    {
        lock (_gate)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _mark = time.GetTimestamp();
            _wall = time.GetUtcNow();
            if (seen is not { } latest)
            {
                _licence = _wall;
                return;
            }

            (_licence, _steps, _toldAt, _untold) = (memory?.Licence ?? latest, [.. memory?.Steps ?? []], memory?.ToldAt, memory?.Untold);
            if (memory is not null && SameRun(memory))
            {
                // The machine has run all the time: its own counter says how long the service was away.
                Advance(memory.Wall, machine.Uptime - memory.Uptime, atStart: false);
                Raise(latest);
                return;
            }

            // Nobody knows how long the machine was off; what another node wrote meanwhile is proven.
            Raise(latest);
            var before = memory?.Wall ?? latest;
            if (before < _wall && latest > before)
            {
                before = latest < _wall ? latest : _wall;
            }

            Advance(before, TimeSpan.Zero, atStart: true);
        }
    }

    /// <summary>Takes a time that somebody else has proven: it never makes the time of the licence earlier.</summary>
    /// <param name="proven">The time.</param>
    public void Learn(DateTimeOffset proven)
    {
        lock (_gate)
        {
            if (Look())
            {
                Raise(proven);
            }
        }
    }

    /// <summary>The system clock is right now: somebody else has compared it (a check-in the portal accepted).</summary>
    public void Confirm()
    {
        lock (_gate)
        {
            if (Look())
            {
                _steps.Clear();
                Raise(_wall);
            }
        }
    }

    /// <summary>Starts again from a time, also an earlier one (spec LIC §9).</summary>
    /// <param name="at">The time; the system clock when none is given.</param>
    public void Reset(DateTimeOffset? at = null)
    {
        lock (_gate)
        {
            Look();
            (_licence, _leap) = (at ?? _wall, TimeSpan.Zero);
            _steps.Clear();
            if (_wall - _licence > Usual)
            {
                _steps.Add(new ForwardStep(_wall - _licence, TimeSpan.Zero, _wall - _licence > _pause));
            }
        }
    }

    /// <summary>What is to be kept for the next run.</summary>
    public ClockMemory Keep()
    {
        lock (_gate)
        {
            Look();
            return new ClockMemory(_licence, _wall, machine.Boot, machine.Uptime, [.. _steps], _toldAt, _untold);
        }
    }

    /// <summary>By how much the time of the licence went forward since the last call while this node did not run.</summary>
    public TimeSpan TakeLeap()
    {
        lock (_gate)
        {
            Look();
            (var leap, _leap) = (_leap, TimeSpan.Zero);
            return leap;
        }
    }

    /// <summary>The change that is to be told now, if there is one; it is told once.</summary>
    public SystemClockChange? TakeChange()
    {
        lock (_gate)
        {
            if (!Look() || _untold is not { } change || (_toldAt is { } last && _licence >= last && _licence - last < TellEvery))
            {
                return null;
            }

            (_untold, _toldAt) = (null, _licence);
            return change;
        }
    }

    /// <summary>A change that could not be told is told later, with what came meanwhile.</summary>
    public void GiveBack(SystemClockChange change)
    {
        lock (_gate)
        {
            _untold = _untold is { } later ? change with { After = later.After, More = change.More + later.More + 1 } : change;
            _toldAt = null;
        }
    }

    // Where the id alone is not certain, the start reckoned from clock and uptime must be the same as well. A clock that was changed while the service was
    // stopped does not fit either: it is then taken for a start, like one of which nothing is known.
    private bool SameRun(ClockMemory memory) =>
        memory.Boot is { } boot && boot == machine.Boot && machine.Uptime >= memory.Uptime
        && (machine.Certain || ((_wall - machine.Uptime) - (memory.Wall - memory.Uptime)).Duration() <= Usual);

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static TimeSpan Sum(IEnumerable<ForwardStep> steps) => steps.Aggregate(TimeSpan.Zero, (sum, step) => sum + step.By);

    private bool Look()
    {
        if (_started)
        {
            var mark = time.GetTimestamp();
            var passed = time.GetElapsedTime(_mark, mark);
            _mark = mark;
            Advance(_wall, passed, atStart: false);
        }

        return _started;
    }

    private void Advance(DateTimeOffset before, TimeSpan passed, bool atStart)
    {
        _wall = time.GetUtcNow();
        for (var i = 0; i < _steps.Count; i++)
        {
            _steps[i] = _steps[i] with { Held = _steps[i].Held + passed };
        }

        _steps.RemoveAll(s => s.Held >= Hold);
        var expected = before + passed;
        var step = _wall - expected;
        if (step.Duration() > Usual + (passed * (1 - Counted)))
        {
            var told = !atStart || step < TimeSpan.Zero || step > _pause;
            if (step < TimeSpan.Zero)
            {
                TakeBack(-step);
            }
            else if (_wall - Sum(_steps) - _licence - passed is var ahead && ahead > Usual)
            {
                // A clock that was behind and is put right is not ahead; what is left of the step is how long the server was off.
                Add(new ForwardStep(step < ahead ? step : ahead, TimeSpan.Zero, told && (step <= ahead || ahead > _pause)));
            }

            if (told)
            {
                _untold = _untold is { } first ? first with { After = _wall, More = first.More + 1 } : new SystemClockChange(expected, _wall, atStart);
            }
        }

        var over = _licence - before;
        var own = _licence + (passed * (over > TimeSpan.Zero && over < _little ? Waiting : Counted));
        var next = Later(own, _wall - Sum(_steps));
        Leap(next - _licence - passed);
        _licence = next;
    }

    // The time of the licence becomes a later one that is proven: so much of the steps forward is confirmed.
    private void Raise(DateTimeOffset proven)
    {
        if (proven <= _licence)
        {
            return;
        }

        Leap(proven - _licence);
        _licence = proven;
        var left = _wall - _licence;
        TakeBack(Sum(_steps) - (left > TimeSpan.Zero ? left : TimeSpan.Zero));
    }

    private void Leap(TimeSpan by) => _leap += by > Usual ? by : TimeSpan.Zero;

    private void Add(ForwardStep step)
    {
        if (_steps.Count == MaxSteps)
        {
            // The two oldest become one, which holds as long as the younger of them.
            _steps[1] = new ForwardStep(_steps[0].By + _steps[1].By, _steps[1].Held, _steps[0].Shown || _steps[1].Shown);
            _steps.RemoveAt(0);
        }

        _steps.Add(step);
    }

    // The last steps forward are undone first.
    private void TakeBack(TimeSpan by)
    {
        while (by > TimeSpan.Zero && _steps.Count > 0)
        {
            var last = _steps[^1];
            _steps.RemoveAt(_steps.Count - 1);
            if (last.By - by is var left && left > Usual)
            {
                _steps.Add(last with { By = left, Shown = last.Shown && left > _pause });
            }

            by -= last.By;
        }
    }
}
