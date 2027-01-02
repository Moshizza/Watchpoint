using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Federation.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>Checks, compares and applies filters (spec FED §6).</summary>
internal static partial class FilterRules
{
    private const int MaxNames = 200;

    public static string Write(FederationFilter filter) => JsonSerializer.Serialize(filter, Documents.Json);

    public static FederationFilter? Read(string? stored) => stored is null ? null : JsonSerializer.Deserialize<FederationFilter>(stored, Documents.Json);

    public static Error? Check(FederationFilter filter)
    {
        List<FieldError> errors = [];
        void Range(string path, int value, int min, int max)
        {
            if (value < min || value > max)
            {
                errors.Add(CommonErrors.OutOfRangeAt(path, min, max));
            }
        }

        void Names(string path, IReadOnlyList<string>? names, bool required = true)
        {
            if (names is null)
            {
                errors.AddRange(required ? [CommonErrors.RequiredAt(path)] : []);
                return;
            }

            Range(path, names.Count, 0, MaxNames);
            if (names.Any(n => n is null || !Name().IsMatch(n)))
            {
                errors.Add(CommonErrors.InvalidFormatAt(path, "group.name or group.*"));
            }
        }

        if (filter.Alarms is { } alarms)
        {
            Range("/filter/alarms/minPriority", alarms.MinPriority, 1, 1_000);
            Range("/filter/alarms/maxPriority", alarms.MaxPriority, alarms.MinPriority, 1_000);
            Range("/filter/alarms/onlyRules", alarms.OnlyRules?.Count ?? 0, 0, MaxNames);
            Range("/filter/alarms/exceptRules", alarms.ExceptRules?.Count ?? -1, 0, MaxNames);
        }

        if (filter.Events is { } events)
        {
            Names("/filter/events/only", events.Only, required: false);
            Names("/filter/events/except", events.Except);
        }

        if (filter.States is { } states)
        {
            Names("/filter/states/properties", states.Properties);
        }

        Range("/filter/eventsPerSecond", filter.EventsPerSecond, 1, FederationFilter.MaxEventsPerSecond);
        Range("/filter/statesPerSecond", filter.StatesPerSecond, 1, FederationFilter.MaxStatesPerSecond);
        return errors.Count == 0 ? null : CommonErrors.ValidationFailed(errors);
    }

    /// <summary>Whether anything can leave the site with the new filter that could not before. In doubt it is so.</summary>
    public static bool Widens(FederationFilter? before, FederationFilter after) =>
        before is null
        || (after.PersonalData && !before.PersonalData)
        || (after.Health && !before.Health)
        || after.EventsPerSecond > before.EventsPerSecond
        || (after.Alarms is { } alarms && (before.Alarms is not { } oldAlarms || alarms.MinPriority < oldAlarms.MinPriority || alarms.MaxPriority > oldAlarms.MaxPriority
            || IsWider(oldAlarms.OnlyRules, alarms.OnlyRules) || oldAlarms.ExceptRules.Except(alarms.ExceptRules).Any()))
        || (after.Events is { } events && (before.Events is not { } oldEvents || events.MinSeverity < oldEvents.MinSeverity
            || IsWider(oldEvents.Only, events.Only) || oldEvents.Except.Except(events.Except, StringComparer.Ordinal).Any()))
        || (after.States is { } states && (before.States is not { } oldStates || states.Properties.Except(oldStates.Properties, StringComparer.Ordinal).Any()));

    public static bool Lets(FederationAlarmFilter? filter, Guid rule, int priority) =>
        filter is not null && priority >= filter.MinPriority && priority <= filter.MaxPriority && filter.OnlyRules?.Contains(rule) != false && !filter.ExceptRules.Contains(rule);

    public static bool Lets(FederationEventFilter? filter, string kind, Severity severity) =>
        filter is not null && severity >= filter.MinSeverity && (filter.Only is null || IsNamed(filter.Only, kind)) && !IsNamed(filter.Except, kind);

    public static bool Lets(FederationStateFilter? filter, string property) => filter is not null && IsNamed(filter.Properties, property);

    private static bool IsNamed(IReadOnlyList<string> names, string name) =>
        names.Any(n => n.EndsWith(".*", StringComparison.Ordinal) ? name.StartsWith(n.AsSpan(0, n.Length - 1), StringComparison.Ordinal) : string.Equals(n, name, StringComparison.Ordinal));

    private static bool IsWider<T>(IReadOnlyList<T>? before, IReadOnlyList<T>? after) => before is not null && (after is null || after.Except(before).Any());

    [GeneratedRegex(@"^[a-z][A-Za-z0-9]*(\.[a-z][A-Za-z0-9]*)*(\.\*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
