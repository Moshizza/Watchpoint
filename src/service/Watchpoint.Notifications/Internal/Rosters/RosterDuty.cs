using NodaTime;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Rosters;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Rosters;

/// <summary>The people on duty on a day of a roster.</summary>
/// <param name="Date">The day, in the time zone of the roster.</param>
/// <param name="Spans">Its spans, without a hole.</param>
internal sealed record DutyDay(DateOnly Date, IReadOnlyList<DutySpan> Spans);

/// <summary>A time in which the same people are on duty.</summary>
/// <param name="From">The start.</param>
/// <param name="To">The end, exclusive.</param>
/// <param name="OnDuty">The people, in the order of calling; none when only the fallback is left.</param>
internal sealed record DutySpan(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<RecipientRef> OnDuty);

/// <summary>Who is on duty (spec NOT §10): the entries in force, in their order; a swap replaces those behind it.</summary>
/// <param name="store">The rosters.</param>
/// <param name="calendars">The calendars; a calendar that does not exist is never active, so its entry is never on duty.</param>
/// <param name="siteTimeZone">The site's time zone.</param>
internal sealed class RosterDuty(NotificationConfigStore store, IQuietHoursCalendar? calendars, Func<string> siteTimeZone) : IOnCallResolver
{
    /// <inheritdoc />
    public async Task<OnCallDuty?> AtAsync(RosterId roster, DateTimeOffset at, CancellationToken ct) =>
        (await store.GetAsync(ct).ConfigureAwait(false)).Rosters.GetValueOrDefault(roster) is { } stored ? At(stored.Document, at) : null;

    /// <summary>Who a roster names at an instant.</summary>
    /// <param name="roster">The roster.</param>
    /// <param name="at">The instant.</param>
    /// <returns>Who is on duty, and the fallback.</returns>
    public OnCallDuty At(RosterDocument roster, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(roster);
        var zone = Zone(roster);
        var local = Instant.FromDateTimeOffset(at).InZone(zone).LocalDateTime;
        var inForce = (roster.Entries ?? []).Where(e => InForce(e, at, local)).OrderBy(e => e.Order).ToList();
        if (inForce.Find(e => e.From is not null || e.To is not null) is { } swap)
        {
            inForce.RemoveAll(e => e.Order > swap.Order);
        }

        return new OnCallDuty([.. Refs(inForce.SelectMany(e => e.Recipients ?? [])).Distinct()], [.. Refs(roster.Fallback ?? [])]);
    }

    /// <summary>Who a roster names on some days, in its time zone.</summary>
    /// <param name="roster">The roster.</param>
    /// <param name="from">The first day.</param>
    /// <param name="to">The last day.</param>
    /// <returns>The time zone, and for each day its spans without a hole: a new one begins where the people on duty change.</returns>
    public (string TimeZone, IReadOnlyList<DutyDay> Days) Plan(RosterDocument roster, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(roster);
        var zone = Zone(roster);
        var entries = (roster.Entries ?? []).Where(e => !(e.From > to) && !(e.To < from.AddDays(-1))).ToList();
        var relevant = roster with { Entries = entries };
        var times = entries.SelectMany(e => e.Ranges ?? []).SelectMany(r => new[] { r.Start, r.End }).Distinct().ToList();
        List<DutyDay> days = [];
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            var day = new LocalDate(date.Year, date.Month, date.Day);
            var (start, end) = (zone.AtStartOfDay(day).ToInstant(), zone.AtStartOfDay(day.PlusDays(1)).ToInstant());
            List<DutySpan> spans = [];
            foreach (var at in Changes(zone, day, start, end, times, entries))
            {
                var onDuty = At(relevant, at.ToDateTimeOffset()).OnDuty;
                if (spans.Count > 0 && spans[^1].OnDuty.SequenceEqual(onDuty))
                {
                    continue;
                }

                if (spans.Count > 0)
                {
                    spans[^1] = spans[^1] with { To = at.ToDateTimeOffset() };
                }

                spans.Add(new DutySpan(at.ToDateTimeOffset(), end.ToDateTimeOffset(), onDuty));
            }

            days.Add(new DutyDay(date, spans));
        }

        return (zone.Id, days);
    }

    /// <summary>The instants of a day at which the people on duty can change: its start, the shifts, the clock and the calendars.</summary>
    private SortedSet<Instant> Changes(DateTimeZone zone, LocalDate day, Instant start, Instant end, List<TimeOnly> times, List<RosterEntryDocument> entries)
    {
        SortedSet<Instant> found = [start];
        foreach (var time in times)
        {
            // Twice in the hour that comes twice; a time that the clock leaves out begins with the new time.
            var mapping = zone.MapLocal(day.At(new LocalTime(time.Hour, time.Minute, time.Second)));
            found.UnionWith(mapping.Count == 0 ? [mapping.LateInterval.Start] : [mapping.First().ToInstant(), mapping.Last().ToInstant()]);
        }

        found.UnionWith(zone.GetZoneIntervals(start, end).Where(i => i.HasStart).Select(i => i.Start));
        foreach (var calendar in entries.Select(e => e.Calendar).Where(c => !string.IsNullOrEmpty(c)).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            var at = start.ToDateTimeOffset();
            while (calendars?.NextTransition(calendar, at) is { } next && next > at && Instant.FromDateTimeOffset(next) < end)
            {
                found.Add(Instant.FromDateTimeOffset(next));
                at = next;
            }
        }

        found.RemoveWhere(i => i < start || i >= end);
        return found;
    }

    private DateTimeZone Zone(RosterDocument roster) => DateTimeZoneProviders.Tzdb.GetZoneOrNull(roster.TimeZone ?? siteTimeZone()) ?? DateTimeZone.Utc;

    private static IEnumerable<RecipientRef> Refs(IEnumerable<RecipientDocument> documents) => documents.Select(d => d.ToRef()).OfType<RecipientRef>();

    private bool InForce(RosterEntryDocument entry, DateTimeOffset at, LocalDateTime local)
    {
        if (entry.Calendar is { Length: > 0 } calendar && calendars?.IsActive(calendar, at) != true)
        {
            return false;
        }

        var today = new DateOnly(local.Year, local.Month, local.Day);
        var time = new TimeOnly(local.Hour, local.Minute, local.Second);
        return entry.Ranges is { Count: > 0 } ranges
            ? ranges.Any(r => (Begins(entry, r, today) && time >= r.Start && (r.End <= r.Start || time < r.End))
                || (r.End <= r.Start && Begins(entry, r, today.AddDays(-1)) && time < r.End))
            : Within(entry, today);
    }

    private static bool Begins(RosterEntryDocument entry, RosterShift shift, DateOnly day) => shift.Days?.Contains(day.DayOfWeek) == true && Within(entry, day);

    private static bool Within(RosterEntryDocument entry, DateOnly day) => !(day < entry.From) && !(day > entry.To);
}
