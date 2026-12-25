using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using NodaTime;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Model;

/// <summary>
/// A time range as a parameter: <c>{ "from": …, "to": … }</c> or <c>{ "relative": "previousDays:7" }</c> (spec RPT §8.1). A relative range is
/// whole local days, so it is as long as the clock changes make it.
/// </summary>
internal sealed partial record ReportRange(DateTimeOffset? From, DateTimeOffset? To, string? Relative, int Count, string? CalendarKey = null)
{
    public const int MaxDays = 366;

    /// <summary>How far back the last period of a calendar is looked for: what SCH answers at once.</summary>
    private static readonly TimeSpan _calendarDays = TimeSpan.FromDays(61);

    private static readonly HashSet<string> _plain = new(["today", "yesterday", "previousWeek", "previousMonth", "previousQuarter", "previousYear", "monthToDate"], StringComparer.Ordinal);

    public static ReportRange? Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var members = value.EnumerateObject().ToDictionary(m => m.Name, m => m.Value, StringComparer.Ordinal);
        if (members.Count == 1 && members.TryGetValue("relative", out var relative) && relative.ValueKind == JsonValueKind.String)
        {
            var text = relative.GetString()!;
            if (_plain.Contains(text))
            {
                return new(null, null, text, 0);
            }

            var parts = text.Split(':');
            if (parts.Length == 2 && parts[0] == "previousCalendarPeriod")
            {
                return CalendarKeyRegex().IsMatch(parts[1]) ? new(null, null, parts[0], 0, parts[1]) : null;
            }

            return parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                && ((parts[0] == "previousDays" && count is >= 1 and <= MaxDays) || (parts[0] == "previousHours" && count is >= 1 and <= MaxDays * 24))
                ? new(null, null, parts[0], count)
                : null;
        }

        return members.Count == 2 && Time(members, "from") is { } from && Time(members, "to") is { } to && from < to && to - from <= TimeSpan.FromDays(MaxDays)
            ? new(from, to, null, 0)
            : null;
    }

    /// <summary>The form with two times.</summary>
    public static JsonElement ToJson(DateTimeOffset from, DateTimeOffset to) => JsonSerializer.SerializeToElement(
        new Dictionary<string, DateTimeOffset> { ["from"] = from.ToUniversalTime(), ["to"] = to.ToUniversalTime() }, ReportJson.Default.DictionaryStringDateTimeOffset);

    /// <summary>The range in time.</summary>
    /// <param name="now">The time of the run.</param>
    /// <param name="zone">The time zone of the report.</param>
    /// <param name="hours">The calendars of the site.</param>
    /// <returns>The range; <see langword="null"/> when the calendar does not exist or no period of it has ended for two months.</returns>
    public (DateTimeOffset From, DateTimeOffset To)? Resolve(DateTimeOffset now, DateTimeZone zone, IOpeningHours? hours)
    {
        if (CalendarKey is { } calendar)
        {
            // A little more than up to now, so that a period that goes on does not seem to end now.
            var start = now - _calendarDays;
            return hours?.PeriodsOf(calendar, start, now.AddMinutes(1))?.LastOrDefault(p => p.To <= now && p.From > start) is { } period ? (period.From, period.To) : null;
        }

        if (From is { } from && To is { } to)
        {
            return (from, to);
        }

        var instant = Instant.FromDateTimeOffset(now);
        var today = instant.InZone(zone).Date;
        var month = new LocalDate(today.Year, today.Month, 1);
        var quarter = new LocalDate(today.Year, (((today.Month - 1) / 3) * 3) + 1, 1);
        var monday = today.PlusDays(1 - (int)today.DayOfWeek);
        return Relative switch
        {
            "previousHours" => (now.AddHours(-Count), now),
            "today" => (Start(today), now),
            "yesterday" => (Start(today.PlusDays(-1)), Start(today)),
            "previousDays" => (Start(today.PlusDays(-Count)), Start(today)),
            "previousWeek" => (Start(monday.PlusDays(-7)), Start(monday)),
            "monthToDate" => (Start(month), now),
            "previousMonth" => (Start(month.PlusMonths(-1)), Start(month)),
            "previousQuarter" => (Start(quarter.PlusMonths(-3)), Start(quarter)),
            _ => (Start(new LocalDate(today.Year - 1, 1, 1)), Start(new LocalDate(today.Year, 1, 1))),
        };

        DateTimeOffset Start(LocalDate day) => day.AtStartOfDayInZone(zone).ToInstant().ToDateTimeOffset();
    }

    /// <summary>The form of a calendar key (SCH §3).</summary>
    [GeneratedRegex(@"^[a-z][a-z0-9-]{1,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CalendarKeyRegex();

    private static DateTimeOffset? Time(Dictionary<string, JsonElement> members, string name) =>
        members.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var time) ? time : null;
}
