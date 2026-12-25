using System.Text.Json;
using NodaTime;
using Watchpoint.Kernel.Ids;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary>Reads checked arguments, and the arguments and periods several sources share.</summary>
internal static class SourceArguments
{
    public const string RangeName = "range";
    public const string LocationsName = "locations";
    public const string PeriodName = "period";
    public const string GroupByName = "groupBy";
    public const string ThenByName = "thenBy";
    public const string UsersName = "users";
    public const string UserGroupsName = "userGroups";

    public static readonly IReadOnlyList<string> Periods = ["hour", "day", "week", "month"];

    public static DataArgument Range { get; } = new(RangeName, ParameterKind.TimeRange, Required: true);

    public static DataArgument Locations { get; } = new(LocationsName, ParameterKind.Scope);

    public static DataArgument Period { get; } = new(PeriodName, ParameterKind.Enum, Options: Periods);

    /// <summary>The persons whose work is shown. To choose them makes a report about named people (spec RPT §5).</summary>
    public static DataArgument Users { get; } = new(UsersName, ParameterKind.Users);

    /// <summary>The same, by group: the members of the time of the run.</summary>
    public static DataArgument UserGroups { get; } = new(UserGroupsName, ParameterKind.UserGroups);

    public static (DateTimeOffset From, DateTimeOffset To) TimesOf(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context) =>
        ReportRange.Parse(arguments[RangeName])!.Resolve(context.Now, DateTimeZoneProviders.Tzdb[context.TimeZone], null)!.Value;

    public static IReadOnlyList<LocationId>? LocationsOf(IReadOnlyDictionary<string, JsonElement> arguments) =>
        arguments.TryGetValue(LocationsName, out var value) && ParameterValues.Ids(value) is { Count: > 0 } ids ? [.. ids.Select(LocationId.From)] : null;

    /// <summary>The persons chosen by <see cref="Users"/> and <see cref="UserGroups"/> together, or <see langword="null"/> when nobody is chosen: that is everybody.</summary>
    public static IReadOnlySet<UserId>? PeopleOf(IReadOnlyDictionary<string, JsonElement> arguments, IUserGroupService? groups)
    {
        var (users, chosen) = (Ids(UsersName), Ids(UserGroupsName));

        // A group without members, or one that is gone, is nobody and not everybody.
        return users.Count + chosen.Count == 0 ? null
            : users.Select(UserId.From).Concat(chosen.SelectMany(id => groups?.Get(UserGroupId.From(id)).TryGetValue(out var group, out _) == true ? group.Members : [])).ToHashSet();

        IReadOnlyList<Guid> Ids(string name) => arguments.TryGetValue(name, out var value) ? ParameterValues.Ids(value) ?? [] : [];
    }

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
