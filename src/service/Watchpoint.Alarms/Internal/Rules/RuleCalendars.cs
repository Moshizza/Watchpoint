using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>The calendars the alarm rules use (SCH §7): <c>activeCalendar</c>, <c>priorityByCalendar</c> and <c>inSchedule</c> in every condition.</summary>
/// <param name="rules">The rules.</param>
internal sealed class RuleCalendars(AlarmRuleService rules) : ICalendarReferenceProvider
{
    /// <inheritdoc />
    public ValueTask<IReadOnlyList<CalendarReference>> GetReferencesAsync(CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<CalendarReference>>([.. rules.UsingCalendars().SelectMany(r => Of(r.Rule, r.Calendars))]);

    /// <inheritdoc />
    public IReadOnlyList<CalendarReference> ReferencesIn(DraftEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Ref.Type != AlarmDocuments.RuleType || entry.Content is not { } content)
        {
            return [];
        }

        try
        {
            var rule = AlarmDocuments.ReadRule(entry.Ref.Id, entry.BaseVersion ?? 0, content);
            return Of(rule, rules.CalendarsOf(rule));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Not a rule: its own validation says so.
            return [];
        }
    }

    private static List<CalendarReference> Of(AlarmRule rule, IReadOnlyList<string> calendars) =>
        [.. calendars.Select(c => new CalendarReference(c, AlarmDocuments.RuleType, rule.Id.Value, rule.Name.Default, AlarmPermissions.ConfigView))];
}

/// <summary>Compiles the rules again when the calendars change, so that a rule whose calendar was missing runs as soon as the calendar exists.</summary>
/// <param name="rules">The rules.</param>
/// <param name="calendars">The calendars.</param>
/// <param name="logger">The logger.</param>
internal sealed class RuleCalendarTrigger(AlarmRuleService rules, ICalendarProbe calendars, ILogger<RuleCalendarTrigger> logger) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        calendars.Changed += OnChanged;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        calendars.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    private void OnChanged(object? sender, EventArgs e) => _ = RecompileAsync();

    private async Task RecompileAsync()
    {
        try
        {
            await rules.CalendarsChangedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AlarmsLog.CalendarRecompileFailed(logger, ex);
        }
    }
}
