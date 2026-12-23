using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Contracts;

/// <summary>The retention categories of <c>wp_historyconfig.settings</c> (spec HIS §8).</summary>
public static class HistoryRetentionCategories
{
    /// <summary>The <c>events</c> table.</summary>
    public const string Events = "events";

    /// <summary>The <c>alarms</c> and <c>alarm_timeline</c> tables (one retention for both).</summary>
    public const string Alarms = "alarms";

    /// <summary>The <c>commands</c> table.</summary>
    public const string Commands = "commands";

    /// <summary>The raw <c>property_changes</c> table.</summary>
    public const string PropertyChanges = "propertyChanges";

    /// <summary>The three aggregate tables (<see cref="HistoryAggregates"/>).</summary>
    public const string Aggregates = "aggregates";

    /// <summary>The personal fields of events (<c>personal</c>, <c>person_refs</c>); consumed by the privacy purge (T5.02).</summary>
    public const string PersonalFields = "personalFields";

    /// <summary>All category names.</summary>
    public static IReadOnlyList<string> All { get; } = [Events, Alarms, Commands, PropertyChanges, Aggregates, PersonalFields];
}

/// <summary>
/// The effective retention of every category (spec HIS §8), resolved from the overrides stored in <c>wp_historyconfig.settings</c>
/// over the spec defaults. An invalid override (out of range, or personal fields longer than events) is ignored: the default
/// applies, the same way a malformed property history policy override is ignored (spec HIS §6).
/// </summary>
/// <param name="Events">Default 365 days, 7–3,650.</param>
/// <param name="Alarms">Default 1,095 days, 30–3,650.</param>
/// <param name="Commands">Default 365 days, 7–3,650.</param>
/// <param name="PropertyChanges">Default 90 days, 1–3,650.</param>
/// <param name="Aggregates">Default 1,095 days, 30–3,650.</param>
/// <param name="PersonalFields">Default 90 days, 1–3,650, never more than <see cref="Events"/>.</param>
public sealed record HistoryRetentionSettings(TimeSpan Events, TimeSpan Alarms, TimeSpan Commands, TimeSpan PropertyChanges, TimeSpan Aggregates, TimeSpan PersonalFields)
{
    /// <summary>The spec defaults (HIS §8).</summary>
    public static HistoryRetentionSettings Default { get; } = new(
        Days(365), Days(1095), Days(365), Days(90), Days(1095), Days(90));

    private static readonly Dictionary<string, (int Min, int Max)> _limits = new(StringComparer.Ordinal)
    {
        [HistoryRetentionCategories.Events] = (7, 3650),
        [HistoryRetentionCategories.Alarms] = (30, 3650),
        [HistoryRetentionCategories.Commands] = (7, 3650),
        [HistoryRetentionCategories.PropertyChanges] = (1, 3650),
        [HistoryRetentionCategories.Aggregates] = (30, 3650),
        [HistoryRetentionCategories.PersonalFields] = (1, 3650),
    };

    /// <summary>Validates one category's number of days: range, and (for <see cref="HistoryRetentionCategories.PersonalFields"/>) at most the events retention.</summary>
    /// <param name="category">The category.</param>
    /// <param name="days">The candidate number of days.</param>
    /// <param name="eventsDays">The effective events retention, to check the personal fields category against; ignored for other categories.</param>
    /// <param name="reason">A short machine-readable reason when invalid: <c>unknown_category</c>, <c>out_of_range</c>, <c>exceeds_category</c>.</param>
    /// <returns><see langword="true"/> when valid.</returns>
    public static bool TryValidate(string category, int days, int eventsDays, out string reason)
    {
        if (!_limits.TryGetValue(category, out var range))
        {
            reason = "unknown_category";
            return false;
        }

        if (days < range.Min || days > range.Max)
        {
            reason = "out_of_range";
            return false;
        }

        if (string.Equals(category, HistoryRetentionCategories.PersonalFields, StringComparison.Ordinal) && days > eventsDays)
        {
            reason = "exceeds_category";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>The typed form of <see cref="TryValidate"/>, for callers (e.g. a future configuration endpoint) that want a <see cref="Result{T}"/>.</summary>
    /// <param name="category">The category.</param>
    /// <param name="days">The candidate number of days.</param>
    /// <param name="eventsDays">The effective events retention.</param>
    /// <returns><paramref name="days"/>, or <see cref="HistoryErrors.InvalidRetention"/>.</returns>
    public static Result<int> Validate(string category, int days, int eventsDays) =>
        TryValidate(category, days, eventsDays, out var reason) ? days : HistoryErrors.InvalidRetention(category, reason);

    /// <summary>
    /// Merges the overrides (days by category, as stored in <c>wp_historyconfig.settings</c>) over <see cref="Default"/>. The events
    /// override, if valid on its own, is resolved first so that a personal-fields override can be checked against it.
    /// </summary>
    /// <param name="overrides">The stored overrides.</param>
    /// <param name="logger">Receives a warning for each override that is ignored.</param>
    /// <returns>The effective settings.</returns>
    public static HistoryRetentionSettings Resolve(IReadOnlyDictionary<string, int> overrides, ILogger? logger = null)
    {
        var result = Default;
        var eventsDays = Default.Events.Days;
        if (overrides.TryGetValue(HistoryRetentionCategories.Events, out var eventsOverride))
        {
            if (TryValidate(HistoryRetentionCategories.Events, eventsOverride, eventsOverride, out var eventsReason))
            {
                result = result with { Events = Days(eventsOverride) };
                eventsDays = eventsOverride;
            }
            else if (logger is not null)
            {
                HistoryLog.RetentionSettingInvalid(logger, HistoryRetentionCategories.Events, eventsOverride, eventsReason);
            }
        }

        foreach (var category in HistoryRetentionCategories.All)
        {
            if (string.Equals(category, HistoryRetentionCategories.Events, StringComparison.Ordinal) || !overrides.TryGetValue(category, out var days))
            {
                continue;
            }

            if (!TryValidate(category, days, eventsDays, out var reason))
            {
                if (logger is not null)
                {
                    HistoryLog.RetentionSettingInvalid(logger, category, days, reason);
                }

                continue;
            }

            result = category switch
            {
                HistoryRetentionCategories.Alarms => result with { Alarms = Days(days) },
                HistoryRetentionCategories.Commands => result with { Commands = Days(days) },
                HistoryRetentionCategories.PropertyChanges => result with { PropertyChanges = Days(days) },
                HistoryRetentionCategories.Aggregates => result with { Aggregates = Days(days) },
                HistoryRetentionCategories.PersonalFields => result with { PersonalFields = Days(days) },
                _ => result,
            };
        }

        return result;
    }

    /// <summary>Expands the categories to the actual table names <see cref="IHistoryStore.ApplyRetentionAsync"/> takes; <see cref="PersonalFields"/> has no table (it is used by the privacy purge, T5.02).</summary>
    /// <returns>The retention by table name.</returns>
    public IReadOnlyDictionary<string, TimeSpan> ToTableRetention() => new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
    {
        ["events"] = Events,
        ["alarms"] = Alarms,
        ["alarm_timeline"] = Alarms,
        ["commands"] = Commands,
        ["property_changes"] = PropertyChanges,
        [HistoryAggregates.EventsHourly] = Aggregates,
        [HistoryAggregates.AlarmsDaily] = Aggregates,
        [HistoryAggregates.PropertyHourly] = Aggregates,
    };

    private static TimeSpan Days(int days) => TimeSpan.FromDays(days);
}
