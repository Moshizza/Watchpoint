using System.Text.Json;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Reports.Internal.Schedules;

/// <summary>The calendars of the schedules, in their triggers and in their relative ranges (SCH §7): such a calendar is neither deleted nor renamed.</summary>
internal sealed class ScheduleCalendars(ScheduleStore store) : ICalendarReferenceProvider
{
    public const string Kind = "reports.schedule";

    public static IReadOnlyList<string> Of(ScheduleDocument document) =>
    [
        .. document.Parameters.Values.Where(v => v.ValueKind == JsonValueKind.Object).Select(v => ReportRange.Parse(v)?.CalendarKey)
            .Prepend((document.Trigger as CalendarTrigger)?.Calendar).OfType<string>().Distinct(StringComparer.Ordinal),
    ];

    public async ValueTask<IReadOnlyList<CalendarReference>> GetReferencesAsync(CancellationToken ct) =>
        [.. (await store.ListAsync(null, ct).ConfigureAwait(false)).SelectMany(s => Of(s.Document).Select(c => new CalendarReference(c, Kind, s.Id, s.Document.Name, ReportPermissions.ScheduleManage)))];
}
