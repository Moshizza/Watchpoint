using System.Text.Json;
using NodaTime;
using Watchpoint.Kernel.Ids;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary>Reads checked arguments, and the arguments and periods several sources share.</summary>
internal static class SourceArguments
{
    public const string RangeName = "range";
    public const string LocationsName = "locations";
    public const string PeriodName = "period";
    public const string GroupByName = "groupBy";
    public const string ThenByName = "thenBy";

    public static readonly IReadOnlyList<string> Periods = ["hour", "day", "week", "month"];

    public static DataArgument Range { get; } = new(RangeName, ParameterKind.TimeRange, Required: true);

    public static DataArgument Locations { get; } = new(LocationsName, ParameterKind.Scope);

    public static DataArgument Period { get; } = new(PeriodName, ParameterKind.Enum, Options: Periods);

    public static (DateTimeOffset From, DateTimeOffset To) TimesOf(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context) =>
        ReportRange.Parse(arguments[RangeName])!.Resolve(context.Now, DateTimeZoneProviders.Tzdb[context.TimeZone], null)!.Value;

    public static IReadOnlyList<LocationId>? LocationsOf(IReadOnlyDictionary<string, JsonElement> arguments) =>
        arguments.TryGetValue(LocationsName, out var value) && ParameterValues.Ids(value) is { Count: > 0 } ids ? [.. ids.Select(LocationId.From)] : null;

    public static string? TextOf(IReadOnlyDictionary<string, JsonElement> arguments, string name) => arguments.TryGetValue(name, out var value) ? value.GetString() : null;

    public static IReadOnlyList<string> GroupsOf(IReadOnlyDictionary<string, JsonElement> arguments) =>
        [.. new[] { TextOf(arguments, GroupByName), TextOf(arguments, ThenByName) }.OfType<string>().Distinct(StringComparer.Ordinal)];

    /// <summary>The start of every period that touches the range, as the database computes them.</summary>
    public static IReadOnlyList<DateTimeOffset>? PeriodsOf(string? period, DateTimeOffset from, DateTimeOffset to, string timeZone)
    {
        if (period is null)
        {
            return null;
        }

        var zone = DateTimeZoneProviders.Tzdb[timeZone];
        var start = Instant.FromDateTimeOffset(from).InZone(zone);
        List<DateTimeOffset> starts = [];
        if (period == "hour")
        {
            for (var at = start.ToInstant() - Duration.FromSeconds((start.Minute * 60) + start.Second) - Duration.FromNanoseconds(start.NanosecondOfSecond);
                 at.ToDateTimeOffset() < to; at += Duration.FromHours(1))
            {
                starts.Add(at.ToDateTimeOffset());
            }

            return starts;
        }

        var day = period switch
        {
            "week" => start.Date.PlusDays(1 - (int)start.DayOfWeek),
            "month" => new LocalDate(start.Year, start.Month, 1),
            _ => start.Date,
        };
        while (day.AtStartOfDayInZone(zone).ToDateTimeOffset() is var at && at < to)
        {
            starts.Add(at.ToUniversalTime());
            day = period switch { "week" => day.PlusWeeks(1), "month" => day.PlusMonths(1), _ => day.PlusDays(1) };
        }

        return starts;
    }

    /// <summary>Names that several objects share get the end of their id, so that they are not taken for one.</summary>
    public static Func<Guid?, string?, string?> Distinct(IEnumerable<(Guid? Id, string? Name)> all)
    {
        var shared = all.Distinct().GroupBy(o => o.Name, StringComparer.Ordinal).Where(g => g.Select(o => o.Id).Distinct().Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        return (id, name) => id is { } value && (name is null || shared.Contains(name)) ? $"{name} (…{value.ToString("N")[^4..]})".Trim() : name;
    }
}
