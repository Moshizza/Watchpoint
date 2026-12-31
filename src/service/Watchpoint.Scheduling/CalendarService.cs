using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using NodaTime;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Scheduling.Internal.Storage;

namespace Watchpoint.Scheduling;

/// <summary>
/// Implementation of ICalendarService (spec SCH §4).
/// Caches active periods per calendar version and day, pure evaluation, transition calculation.
/// </summary>
public sealed class CalendarService : ICalendarService
{
    private readonly ILogger<CalendarService> _logger;
    private readonly ConcurrentDictionary<string, Calendar> _calendarsByKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<CalendarId, Calendar> _calendarsById = new();
    private readonly ConcurrentDictionary<HolidaySetId, HolidaySet> _holidaySets = new();
    private readonly HashSet<string> _loggedUnknownKeys = [];
    private readonly Lock _loggedKeysGate = new();

    /// <summary>Held by every writer: the two maps of the calendars change together. Readers need no lock, and events are raised outside it.</summary>
    private readonly Lock _writing = new();
    private volatile string? _siteTimeZone;

    /// <summary>Creates a CalendarService.</summary>
    /// <param name="logger">The logger.</param>
    public CalendarService(ILogger<CalendarService> logger) => _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>Gets or sets the time zone of the site (IANA), that of every calendar without one of its own: another one announces them.</summary>
    public string? SiteTimeZone
    {
        get => _siteTimeZone;
        set
        {
            Dictionary<string, CalendarId> changed;
            lock (_writing)
            {
                if (_siteTimeZone == value)
                {
                    return;
                }

                _siteTimeZone = value;
                changed = _calendarsById.Values.Where(c => string.IsNullOrEmpty(c.TimeZone)).ToDictionary(c => c.Key, c => c.Id, StringComparer.Ordinal);
            }

            Announce(changed);
        }
    }

    /// <inheritdoc/>
    public event EventHandler<CalendarChangedEventArgs>? Changed;

    /// <summary>Gets every calendar.</summary>
    internal IReadOnlyCollection<Calendar> Calendars => [.. _calendarsById.Values];

    /// <inheritdoc/>
    public IReadOnlyCollection<Calendar> GetAll() => Calendars;

    /// <inheritdoc/>
    public string RevisionOf(string calendarKey) => !_calendarsByKey.TryGetValue(calendarKey, out var calendar) ? "" : string.Create(CultureInfo.InvariantCulture,
        $"{calendar.Id.Value:N}/{calendar.Version}/{(string.IsNullOrEmpty(calendar.TimeZone) ? _siteTimeZone : null)}/{string.Join(',', calendar.HolidaySets.Select(h => $"{h.Set.Value:N}:{FindHolidaySet(h.Set)?.Version}"))}");

    /// <summary>Gets every holiday set.</summary>
    internal IReadOnlyCollection<HolidaySet> HolidaySets => [.. _holidaySets.Values];

    /// <summary>Finds a calendar.</summary>
    /// <param name="id">The calendar.</param>
    /// <returns>The calendar, or <see langword="null"/>.</returns>
    internal Calendar? Find(CalendarId id) => _calendarsById.GetValueOrDefault(id);

    /// <summary>Finds a holiday set.</summary>
    /// <param name="id">The holiday set.</param>
    /// <returns>The holiday set, or <see langword="null"/>.</returns>
    internal HolidaySet? FindHolidaySet(HolidaySetId id) => _holidaySets.GetValueOrDefault(id);

    /// <summary>Replaces everything by what is stored (start-up, reload after a publish of another node) and announces every calendar that is new, different or gone.</summary>
    /// <param name="calendars">The stored calendars.</param>
    /// <param name="holidaySets">The stored holiday sets.</param>
    internal void Load(IReadOnlyList<Calendar> calendars, IReadOnlyList<HolidaySet> holidaySets)
    {
        var keptSets = holidaySets.Select(h => h.Id).ToHashSet();
        var kept = calendars.Select(c => c.Id).ToHashSet();
        Dictionary<string, CalendarId> changed;
        lock (_writing)
        {
            changed = Write(new SchedulingWrite(
                [.. holidaySets.Where(h => FindHolidaySet(h.Id)?.Version != h.Version)],
                [.. _holidaySets.Keys.Where(id => !keptSets.Contains(id))],
                [.. calendars.Where(c => Find(c.Id)?.Version != c.Version)],
                [.. _calendarsById.Keys.Where(id => !kept.Contains(id))]));
        }

        Announce(changed);
    }

    /// <summary>
    /// Puts committed changes in force, then announces every calendar whose evaluation may differ: those written or deleted, a key a calendar
    /// gave up, and the calendars that use a changed holiday set.
    /// </summary>
    /// <param name="write">The changes.</param>
    internal void ApplyCommitted(SchedulingWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        Dictionary<string, CalendarId> changed;
        lock (_writing)
        {
            changed = Write(write);
        }

        Announce(changed);
    }

    /// <summary>Changes the maps, under the lock of the writers.</summary>
    /// <returns>The calendars to announce, by key.</returns>
    private Dictionary<string, CalendarId> Write(SchedulingWrite write)
    {
        var changed = new Dictionary<string, CalendarId>(StringComparer.Ordinal);
        foreach (var set in write.HolidaySets)
        {
            _holidaySets[set.Id] = set;
        }

        // Every old key goes before a new one comes: calendars may exchange keys.
        foreach (var id in write.DeletedCalendars.Concat(write.Calendars.Select(c => c.Id)))
        {
            if (_calendarsById.TryGetValue(id, out var old) && write.Calendars.All(c => c.Key != old.Key))
            {
                _calendarsByKey.TryRemove(old.Key, out _);
                changed[old.Key] = id;
            }
        }

        foreach (var id in write.DeletedCalendars)
        {
            _calendarsById.TryRemove(id, out _);
        }

        foreach (var calendar in write.Calendars)
        {
            _calendarsById[calendar.Id] = calendar;
            _calendarsByKey[calendar.Key] = calendar;
            changed[calendar.Key] = calendar.Id;
        }

        foreach (var id in write.DeletedHolidaySets)
        {
            _holidaySets.TryRemove(id, out _);
        }

        var sets = write.HolidaySets.Select(h => h.Id).Concat(write.DeletedHolidaySets).ToHashSet();
        foreach (var calendar in _calendarsById.Values.Where(c => c.HolidaySets.Any(h => sets.Contains(h.Set))))
        {
            changed[calendar.Key] = calendar.Id;
        }

        return changed;
    }

    private void Announce(Dictionary<string, CalendarId> changed)
    {
        foreach (var (key, id) in changed)
        {
            Changed?.Invoke(this, new CalendarChangedEventArgs(key, id));
        }
    }

    /// <summary>Adds or updates a calendar in memory and raises Changed event.</summary>
    public Result<bool> Upsert(Calendar calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);

        var val = CalendarEvaluation.ValidateCalendar(calendar);
        if (!val.IsSuccess)
        {
            return val;
        }

        lock (_writing)
        {
            if (_calendarsByKey.TryGetValue(calendar.Key, out var existing) && existing.Id != calendar.Id)
            {
                return SchedulingErrors.CalendarKeyTaken(calendar.Key);
            }

            if (_calendarsById.TryGetValue(calendar.Id, out var previous) && previous.Key != calendar.Key)
            {
                _calendarsByKey.TryRemove(previous.Key, out _);
            }

            _calendarsByKey[calendar.Key] = calendar;
            _calendarsById[calendar.Id] = calendar;
        }

        Changed?.Invoke(this, new CalendarChangedEventArgs(calendar.Key, calendar.Id));
        return true;
    }

    /// <summary>Adds or updates a holiday set in memory.</summary>
    public void UpsertHolidaySet(HolidaySet holidaySet)
    {
        ArgumentNullException.ThrowIfNull(holidaySet);
        lock (_writing)
        {
            _holidaySets[holidaySet.Id] = holidaySet;
        }
    }

    /// <inheritdoc/>
    public bool IsActive(string calendarKey, DateTimeOffset instant)
    {
        if (!_calendarsByKey.TryGetValue(calendarKey, out var cal))
        {
            bool shouldLog = false;
            lock (_loggedKeysGate)
            {
                if (_loggedUnknownKeys.Add(calendarKey))
                {
                    shouldLog = true;
                }
            }

            if (shouldLog)
            {
                SchedulingLog.UnknownCalendarKey(_logger, calendarKey);
            }

            return false;
        }

        return CalendarEvaluation.IsActive(cal, instant, _holidaySets, _siteTimeZone);
    }

    /// <inheritdoc/>
    public Result<bool> IsActiveStrict(CalendarId id, DateTimeOffset instant)
    {
        if (!_calendarsById.TryGetValue(id, out var cal))
        {
            return SchedulingErrors.CalendarNotFound(id);
        }

        return CalendarEvaluation.IsActive(cal, instant, _holidaySets, _siteTimeZone);
    }

    /// <inheritdoc/>
    public Result<Calendar> Get(string key)
    {
        if (!_calendarsByKey.TryGetValue(key, out var cal))
        {
            return SchedulingErrors.CalendarNotFound(key);
        }

        return cal;
    }

    /// <inheritdoc/>
    public IReadOnlyList<ActivePeriod> GetPeriods(string calendarKey, DateTimeOffset from, DateTimeOffset to)
    {
        if (to < from)
        {
            return [];
        }

        var limit = from.AddDays(62);
        var effectiveTo = to > limit ? limit : to;

        if (!_calendarsByKey.TryGetValue(calendarKey, out var cal))
        {
            return [];
        }

        var zone = CalendarEvaluation.ResolveZone(cal, _siteTimeZone);
        var startLocal = Instant.FromDateTimeOffset(from).InZone(zone).Date.PlusDays(-1);
        var endLocal = Instant.FromDateTimeOffset(effectiveTo).InZone(zone).Date.PlusDays(1);

        var periods = new List<ActivePeriod>();
        for (var d = startLocal; d <= endLocal; d = d.PlusDays(1))
        {
            var dateOnly = new DateOnly(d.Year, d.Month, d.Day);
            var ranges = CalendarEvaluation.GetActiveRangesForDate(cal, dateOnly, _holidaySets);
            var dayPeriods = CalendarEvaluation.ConvertToUtcPeriods(d, ranges, zone);

            foreach (var p in dayPeriods)
            {
                if (p.End > from && p.Start < effectiveTo)
                {
                    var clampedStart = p.Start < from ? from : p.Start;
                    var clampedEnd = p.End > effectiveTo ? effectiveTo : p.End;
                    if (clampedStart < clampedEnd)
                    {
                        periods.Add(new ActivePeriod(clampedStart, clampedEnd));
                    }
                }
            }
        }

        return MergePeriods(periods);
    }

    /// <inheritdoc/>
    public DateTimeOffset? NextTransition(string calendarKey, DateTimeOffset after, int maxDaysAhead = 400)
    {
        if (!_calendarsByKey.TryGetValue(calendarKey, out var cal))
        {
            return null;
        }

        var zone = CalendarEvaluation.ResolveZone(cal, _siteTimeZone);
        var afterInstant = Instant.FromDateTimeOffset(after);
        var startLocalDate = afterInstant.InZone(zone).Date;
        var endLocalDate = startLocalDate.PlusDays(maxDaysAhead);

        bool currentActive = IsActive(calendarKey, after);
        var transitions = new SortedSet<DateTimeOffset>();

        for (var d = startLocalDate; d <= endLocalDate; d = d.PlusDays(1))
        {
            var dateOnly = new DateOnly(d.Year, d.Month, d.Day);
            var ranges = CalendarEvaluation.GetActiveRangesForDate(cal, dateOnly, _holidaySets);
            var dayPeriods = CalendarEvaluation.ConvertToUtcPeriods(d, ranges, zone);

            foreach (var p in dayPeriods)
            {
                if (p.Start > after)
                {
                    transitions.Add(p.Start);
                }

                if (p.End > after)
                {
                    transitions.Add(p.End);
                }
            }

            // The next days begin nothing earlier than this: what is before it can be judged now.
            var nextDay = d == endLocalDate ? DateTimeOffset.MaxValue : zone.AtStartOfDay(d.PlusDays(1)).ToDateTimeOffset();
            while (transitions.Count > 0 && transitions.Min <= nextDay)
            {
                var t = transitions.Min;
                if (IsActive(calendarKey, t.AddMilliseconds(1)) != currentActive)
                {
                    return t;
                }

                transitions.Remove(t);
            }
        }

        return null;
    }

    private static List<ActivePeriod> MergePeriods(List<ActivePeriod> periods)
    {
        if (periods.Count <= 1)
        {
            return periods;
        }

        var sorted = periods.OrderBy(p => p.Start).ToList();
        var merged = new List<ActivePeriod>();
        var current = sorted[0];

        for (int i = 1; i < sorted.Count; i++)
        {
            var next = sorted[i];
            if (next.Start <= current.End)
            {
                var maxEnd = next.End > current.End ? next.End : current.End;
                current = new ActivePeriod(current.Start, maxEnd);
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }

        merged.Add(current);
        return merged;
    }
}
