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
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Ids;
using EventCategory = Watchpoint.History.Contracts.EventCategory;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Reports.Tests;

internal sealed class FakeCommands : ICommandHistoryReader
{
    public List<CommandHistoryRow> Rows { get; } = [];

    public List<(ICurrentUser Reader, bool Mine)> Asked { get; } = [];

    public IReadOnlyList<UserId>? Issuers { get; private set; }

    public static CommandHistoryRow Row(string path, CommandHistoryState state, int device = 1, int user = 7, string? reason = null, int minutes = 60) => new(Guid.CreateVersion7(),
        R.Now.AddMinutes(-minutes), null, TestIds.Device(device).Value, "Door " + device, path, default, default, TestIds.User(user).Value, reason, 1, 1, state, null, null, null,
        R.Now.AddMinutes(-minutes).AddSeconds(3), null, 1, null);

    public Task<Result<Page<CommandHistoryRow>>> QueryAsync(ICurrentUser reader, CommandHistoryQuery query, bool mine, PageRequest page, CancellationToken ct)
    {
        lock (Asked)
        {
            Asked.Add((reader, mine));
        }

        Issuers = query.Issuers;
        return Task.FromResult<Result<Page<CommandHistoryRow>>>(new Page<CommandHistoryRow>([.. Rows.Where(r => r.RequestedAt >= query.From && r.RequestedAt < query.To
            && (query.Issuers is null || query.Issuers.Any(u => u.Value == r.IssuerUser))).Take(page.Limit)], null));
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

    public Task<AuditEntry?> GetAsync(long id, AuditReader? reader, CancellationToken ct) => throw new NotSupportedException();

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

/// <summary>Values per hour of the properties of devices.</summary>
internal sealed class FakeSeries : IHistoryQueries
{
    public List<(DeviceId Device, SeriesPoint Point)> Hours { get; } = [];

    public List<SeriesQuery> Asked { get; } = [];

    public void Add(int device, DateTimeOffset hour, decimal min, decimal mean, decimal max, int count) => Hours.Add((TestIds.Device(device), new SeriesPoint(hour, null, min, mean, max, count)));

    public Task<Result<IReadOnlyList<SeriesPoint>>> QuerySeriesAsync(SeriesQuery query, CancellationToken ct)
    {
        lock (Asked)
        {
            Asked.Add(query);
        }

        return Task.FromResult<Result<IReadOnlyList<SeriesPoint>>>(Hours.Where(h => h.Device == query.Device && h.Point.Time >= query.From && h.Point.Time < query.To).Select(h => h.Point).ToList());
    }

    public Task<Result<Page<Watchpoint.History.Contracts.JournalEvent>>> QueryEventsAsync(Watchpoint.History.Contracts.EventQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<AlarmTimelineEntry>>> GetAlarmTimelineAsync(AlarmId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<Page<AlarmHistoryRow>>> QueryAlarmsAsync(AlarmHistoryQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<Page<CommandHistoryRow>>> QueryCommandsAsync(CommandHistoryQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<HistoryAlarmStatsRow>>> QueryAlarmStatsAsync(AlarmStatsQuery query, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<HistoryEventStatsRow>>> QueryEventStatsAsync(EventStatsQuery query, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<BucketCount>>> CountAsync(CountQuery query, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>One type, <c>env.sensor</c>, with a temperature in °C.</summary>
internal sealed class FakeTypes : ITypeCatalog
{
    public static readonly PropertyPath Temperature = PropertyPath.FromTrusted("temperature.value");

    private static readonly DeviceTypeDefinition _sensor = new()
    {
        Ref = new TypeRef(TypeId.FromTrusted("env.sensor"), new SemVersion(1, 0, 0)),
        Role = TypeRole.Device,
        Category = Category.BuildingManagement,
        Source = "test",
        Lineage = [],
        Capabilities = new Dictionary<CapabilityId, CapabilityUseDefinition>(),
        Properties = new Dictionary<PropertyPath, PropertyDefinition>
        {
            [Temperature] = new(Temperature, "decimal", [], "°C", null, 1, null, null, null, false, new HistoryPolicy("everyChange"), null, null, null),
        },
        Commands = new Dictionary<CommandPath, CommandDefinition>(),
        Events = new Dictionary<EventPath, EventDefinition>(),
        Attributes = new ParameterSchema(R.Json("{}")),
        AllowedChildTypes = [],
        LicenceClass = default,
        Display = null!,
        StateOverrides = [],
        DefaultAlarmRules = [],
        DefaultLinks = [],
    };

    public event EventHandler<CatalogChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public long Revision => 1;

    public Result<DeviceTypeDefinition> Get(TypeRef type) => type == _sensor.Ref ? _sensor : Error.NotFound("model.type.not_found");

    public Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) => throw new NotSupportedException();

    public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => throw new NotSupportedException();

    public Result<CapabilityDefinition> GetCapability(CapabilityId id, SemVersion version) => throw new NotSupportedException();

    public Task<Result<CatalogChange>> RegisterPackageAsync(PackageId package, SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UnregisterPackageAsync(PackageId package, SemVersion packageVersion, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>Groups of users by the number of their id.</summary>
internal sealed class FakeGroups : IUserGroupService
{
    private readonly Dictionary<UserGroupId, UserGroup> _groups = [];

    public Guid Add(LocalizedName name, params UserId[] members)
    {
        var id = UserGroupId.New();
        _groups[id] = new UserGroup(id, name, null, members, [], 1);
        return id.Value;
    }

    public Result<UserGroup> Get(UserGroupId id) => _groups.TryGetValue(id, out var group) ? group : Error.NotFound("rights.group.not_found");

    public IReadOnlyList<UserGroup> List() => [.. _groups.Values];

    public Task<Result<UserGroup>> CreateAsync(LocalizedName name, string? description, IReadOnlyList<UserId> members, IReadOnlyList<UserId> managers, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<UserGroup>> UpdateAsync(UserGroupId id, UserGroupUpdate update, long expectedVersion, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(UserGroupId id, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<UserId>>> BulkAsync(UserGroupId id, GroupBulkAction action, DateTimeOffset? parameter, UserId actor, CancellationToken ct) => throw new NotSupportedException();
}
