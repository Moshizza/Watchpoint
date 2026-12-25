using NodaTime;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Rosters;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Rosters;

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
        var zone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(roster.TimeZone ?? siteTimeZone()) ?? DateTimeZone.Utc;
        var local = Instant.FromDateTimeOffset(at).InZone(zone).LocalDateTime;
        var inForce = (roster.Entries ?? []).Where(e => InForce(e, at, local)).OrderBy(e => e.Order).ToList();
        if (inForce.Find(e => e.From is not null || e.To is not null) is { } swap)
        {
            inForce.RemoveAll(e => e.Order > swap.Order);
        }

        return new OnCallDuty([.. Refs(inForce.SelectMany(e => e.Recipients ?? [])).Distinct()], [.. Refs(roster.Fallback ?? [])]);
    }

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
