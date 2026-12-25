using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Testing.Ids;
using EventCategory = Watchpoint.History.Contracts.EventCategory;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Reports.Tests;

internal sealed class FakeCommands : ICommandHistoryReader
{
    public List<CommandHistoryRow> Rows { get; } = [];

    public List<(ICurrentUser Reader, bool Mine)> Asked { get; } = [];

    public static CommandHistoryRow Row(string path, CommandHistoryState state, int device = 1, int user = 7, string? reason = null, int minutes = 60) => new(Guid.CreateVersion7(),
        R.Now.AddMinutes(-minutes), null, TestIds.Device(device).Value, "Door " + device, path, default, default, TestIds.User(user).Value, reason, 1, 1, state, null, null, null,
        R.Now.AddMinutes(-minutes).AddSeconds(3), null, 1, null);

    public Task<Result<Page<CommandHistoryRow>>> QueryAsync(ICurrentUser reader, CommandHistoryQuery query, bool mine, PageRequest page, CancellationToken ct)
    {
        Asked.Add((reader, mine));
        return Task.FromResult<Result<Page<CommandHistoryRow>>>(new Page<CommandHistoryRow>([.. Rows.Where(r => r.RequestedAt >= query.From && r.RequestedAt < query.To).Take(page.Limit)], null));
    }
}

internal sealed class FakeAudit : IAuditQuery, IAuditSink
{
    public List<AuditEntry> Entries { get; } = [];

    public List<AuditRecord> Written { get; } = [];

    public Exception? Failure { get; set; }

    public AuditQuery? Asked { get; private set; }

    public Task<Result<Page<AuditEntry>>> QueryAsync(AuditQuery query, PageRequest page, CancellationToken ct)
    {
        Asked = query;
        return Task.FromResult<Result<Page<AuditEntry>>>(new Page<AuditEntry>([.. Entries.Where(e => e.OccurredAt >= query.From && e.OccurredAt < query.To).Take(page.Limit)], null));
    }

    public Task<AuditEntry?> GetAsync(long id, CancellationToken ct) => throw new NotSupportedException();

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        Written.Add(record);
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeMaintenance : IMaintenanceService
{
    public List<MaintenancePeriod> Periods { get; } = [];

    public Task<Page<MaintenancePeriod>> HistoryAsync(DateTimeOffset from, DateTimeOffset to, PageRequest page, CancellationToken ct) => Task.FromResult(new Page<MaintenancePeriod>([.. Periods], null));

    public Task<Result<MaintenanceImpact>> PreviewImpactAsync(MaintenanceScope scope, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<MaintenancePeriod>> StartAsync(StartMaintenanceRequest request, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<MaintenancePeriod>> ExtendAsync(Guid id, DateTimeOffset newExpectedEnd, string? reason, UserId actor, long expectedVersion, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<MaintenancePeriod>> EndAsync(Guid id, UserId actor, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>Open from 8:00 to 18:00 UTC on every day.</summary>
internal sealed class OpeningHours : IOpeningHours
{
    public IReadOnlyList<ReportCalendar> Calendars => [];

    public IReadOnlyList<OpenPeriod>? PeriodsOf(string calendar, DateTimeOffset after, DateTimeOffset before) => calendar != "opening" ? null
        : [.. Enumerable.Range(0, (int)(before - after).TotalDays + 2).Select(d => new OpenPeriod(Day(after, d).AddHours(8), Day(after, d).AddHours(18))).Where(p => p.To > after && p.From < before)];

    public DateTimeOffset? NextEdge(string calendar, PeriodEdge edge, DateTimeOffset after) => calendar != "opening" ? null
        : Enumerable.Range(0, 2).Select(d => Day(after, d).AddHours(edge == PeriodEdge.Start ? 8 : 18)).First(t => t > after);

    private static DateTimeOffset Day(DateTimeOffset from, int days) => new(from.UtcDateTime.Date.AddDays(days), TimeSpan.Zero);
}

internal static class E
{
    public static JournalEvent Event(string kind, DateTimeOffset time, int source = 1, Severity severity = Severity.Normal, EventCategory category = EventCategory.Device, string? title = null,
        params (string Name, string Value)[] payload) => new(Guid.CreateVersion7(), 1, kind, category, severity, null, time,
        new EventSource(TestIds.Device(source).Value, false, "Door " + source, "ac.door", source % 2 == 0 ? Places.SouthFloor : Places.NorthFloor, [], null, []), new RecordOrigin(RecordOriginType.User, TestIds.User(7).Value),
        payload.ToDictionary(p => p.Name, p => WpValue.String(p.Value)), Message.Of(title ?? "capabilities." + kind.Replace(".", ".events.", StringComparison.Ordinal) + ".title"), RecordCorrelation.None, []);
}
