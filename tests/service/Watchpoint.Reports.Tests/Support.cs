using System.Runtime.CompilerServices;
using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Ids;
using Watchpoint.Testing.Time;
using Xunit;
using EventQuery = Watchpoint.Events.Contracts.EventQuery;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Reports.Tests;

/// <summary>A person with permissions and visible places.</summary>
internal sealed class Reader(params string[] permissions) : ICurrentUser, IVisibleScope
{
    public HashSet<string> Permissions { get; } = [.. permissions];

    public HashSet<DeviceId>? VisibleDevices { get; init; }

    public HashSet<LocationId>? VisibleLocations { get; init; }

    public bool IsAuthenticated => true;

    public UserId UserId { get; init; } = TestIds.User(1);

    public SessionId SessionId => default;

    public ClientKind ClientKind => ClientKind.Desktop;

    public bool IsAdministrator => false;

    public string Language => "en";

    public bool IsEverything => VisibleDevices is null;

    public IReadOnlySet<DeviceId>? Devices => VisibleDevices;

    public IReadOnlySet<LocationId>? Locations => VisibleLocations;

    public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(Permissions.Contains(permission.Value));

    public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(this);
}

/// <summary>A source that answers what it is told and remembers what it was asked.</summary>
internal sealed class FakeSource(string key, IReadOnlyList<DataColumn> columns, params string[] permissions) : IReportDataSource
{
    public FakeSource(string key, IReadOnlyList<DataColumn> columns, bool sensitive)
        : this(key, columns) => Descriptor = Descriptor with { Sensitive = sensitive };

    private readonly Lock _gate = new();
    private int _running;

    public List<IReadOnlyDictionary<string, JsonElement>> Asked { get; } = [];

    public List<ReportContext> Contexts { get; } = [];

    public int MostAtOnce { get; private set; }

    public Func<IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<Result<DataSet>>>? Answer { get; set; }

    public IReadOnlyList<object?[]> Rows { get; set; } = [];

    public IReadOnlyList<DateTimeOffset>? Periods { get; set; }

    public bool Sensitive
    {
        set => Descriptor = Descriptor with { Sensitive = value };
    }

    public DataSourceDescriptor Descriptor { get; private set; } = new(key, permissions,
        [
            new("range", ParameterKind.TimeRange, Required: true), new("locations", ParameterKind.Scope), new("top", ParameterKind.Number),
            new("by", ParameterKind.Enum, Options: ["a", "b"]),
        ], columns);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        lock (_gate)
        {
            Asked.Add(arguments);
            Contexts.Add(context);
            MostAtOnce = Math.Max(MostAtOnce, ++_running);
        }

        try
        {
            return Answer is null ? new DataSet(columns, Rows, Periods: Periods) : await Answer(arguments, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _running--;
            }
        }
    }
}

internal sealed class Names : IReportNames
{
    public LocalizedName Site => LocalizedName.Of("Harbour <Site>");

    public Task<IReadOnlyList<string>> LocationsAsync(IReadOnlyList<LocationId> ids, ICurrentUser reader, string culture, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([.. ids.Select(i => "Place " + i.Value.ToString("N")[^1])]);

    public Task<IReadOnlyList<string>> DevicesAsync(IReadOnlyList<DeviceId> ids, ICurrentUser reader, string culture, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([.. ids.Select(i => "Device " + i.Value.ToString("N")[^1])]);
}

/// <summary>A registry with a site, two buildings and a floor of the same name in each.</summary>
internal sealed class Places : IRegistryReader
{
    public static readonly LocationId Root = TestIds.Location(1);
    public static readonly LocationId North = TestIds.Location(2);
    public static readonly LocationId South = TestIds.Location(3);
    public static readonly LocationId NorthFloor = TestIds.Location(4);
    public static readonly LocationId SouthFloor = TestIds.Location(5);

    private readonly Dictionary<LocationId, Location> _all = new[]
    {
        New(Root, null, "Harbour"), New(North, Root, "North"), New(South, Root, "South"), New(NorthFloor, North, "Floor 1", "Étage 1"), New(SouthFloor, South, "Floor 1", "Étage 1"),
    }.ToDictionary(l => l.Id);

    public event EventHandler<RegistryChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public long Revision => 1;

    public Site Site { get; set; } = new(TestIds.Site(1), LocalizedName.Of("Harbour"), "Europe/Paris", 1);

    public Result<Location> GetLocation(LocationId id) => _all.TryGetValue(id, out var l) ? l : Error.NotFound("registry.location.not_found");

    public IReadOnlyList<Location> GetLocationTree() => [.. _all.Values];

    public IReadOnlyList<Location> GetAncestors(LocationId id)
    {
        List<Location> above = [];
        for (var at = _all[id].ParentId; at is { } parent; at = _all[parent].ParentId)
        {
            above.Insert(0, _all[parent]);
        }

        return above;
    }

    public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

    public Dictionary<DeviceId, Device> Devices { get; } = [];

    /// <summary>A thermometer, or another type.</summary>
    public void Add(int device, string name, string type = "env.sensor") => Devices[TestIds.Device(device)] = new Device(TestIds.Device(device), new TypeRef(TypeId.FromTrusted(type), new SemVersion(1, 0, 0)),
        ServerId.New(), null, "n" + device, null, name, NorthFloor, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, R.Now, 1);

    public Result<Device> GetDevice(DeviceId id) => Devices.TryGetValue(id, out var device) ? device : Error.NotFound("registry.device.not_found");

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) => throw new NotSupportedException();

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => throw new NotSupportedException();

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => throw new NotSupportedException();

    public Result<DeviceLink> GetLink(LinkId id) => throw new NotSupportedException();

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page) => throw new NotSupportedException();

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<Tag> GetTags() => throw new NotSupportedException();

    public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => throw new NotSupportedException();

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();

    private static Location New(LocationId id, LocationId? parent, string name, string? fr = null) => new(id, parent,
        fr is null ? LocalizedName.Of(name) : new LocalizedName(name, new Dictionary<string, string> { ["fr"] = fr }), LocationKind.Floor, "p", 1, null, null, null, 0, 1);
}

/// <summary>The blocks of a report are read side by side, so what was asked is written down under a lock.</summary>
internal sealed class FakeAlarms : IAlarmHistoryReader
{
    public List<(ICurrentUser Reader, AlarmStatsQuery Query)> Stats { get; } = [];

    public List<(ICurrentUser Reader, AlarmHistoryQuery Query, PageRequest Page)> Lists { get; } = [];

    public Func<AlarmStatsQuery, IReadOnlyList<HistoryAlarmStatsRow>> StatsRows { get; set; } = _ => [];

    public List<AlarmHistoryRow> Alarms { get; } = [];

    public IReadOnlyList<(string Name, int From)> Bands { get; set; } = [("critical", 1), ("high", 100), ("low", 600)];

    public LocalizedName? RuleName(string ruleKey) => ruleKey == "door.forced" ? new LocalizedName("Door forced", new Dictionary<string, string> { ["fr"] = "Porte forcée", ["ar"] = "فتح الباب عنوة" }) : null;

    public Task<Result<Page<AlarmHistoryRow>>> QueryAsync(ICurrentUser reader, AlarmHistoryQuery query, PageRequest page, CancellationToken ct)
    {
        lock (Lists)
        {
            Lists.Add((reader, query, page));
        }

        var from = page.Cursor is null ? 0 : int.Parse(page.Cursor, System.Globalization.CultureInfo.InvariantCulture);
        var next = from + page.Limit;
        return Task.FromResult<Result<Page<AlarmHistoryRow>>>(new Page<AlarmHistoryRow>([.. Alarms.Skip(from).Take(page.Limit)],
            next < Alarms.Count ? next.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
    }

    public Task<Result<IReadOnlyList<HistoryAlarmStatsRow>>> StatsAsync(ICurrentUser reader, AlarmStatsQuery query, CancellationToken ct)
    {
        lock (Stats)
        {
            Stats.Add((reader, query));
        }

        return Task.FromResult(Result.Success(StatsRows(query)));
    }
}

internal sealed class FakeEvents : IEventReader, IEventTypeLister
{
    public List<(ICurrentUser Reader, EventQuery Query, string? Period, string TimeZone, IReadOnlyList<HistoryEventGroup> GroupBy)> Stats { get; } = [];

    public IReadOnlyList<HistoryEventStatsRow> Rows { get; set; } = [];

    public IReadOnlyList<EventTypeInfo> List() => [new("identity.signInFailed", "system", "warning", "events.identity.signInFailed.title", null)];

    public Task<EventQuery> WithinAsync(ICurrentUser reader, EventQuery query, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<JournalEvent>> FindAsync(ICurrentUser reader, Guid id, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The events of the journal, in any order.</summary>
    public List<JournalEvent> Journal { get; } = [];

    public List<(ICurrentUser Reader, EventQuery Query)> Lists { get; } = [];

    public Task<Result<Page<JournalEvent>>> QueryAsync(ICurrentUser reader, EventQuery query, PageRequest page, CancellationToken ct)
    {
        lock (Lists)
        {
            Lists.Add((reader, query));
        }

        if (query.To - query.From > TimeSpan.FromDays(EventJournalLimits.MaxQueryDays))
        {
            return Task.FromResult<Result<Page<JournalEvent>>>(EventErrors.RangeTooLarge(EventJournalLimits.MaxQueryDays));
        }

        var from = page.Cursor is null ? 0 : int.Parse(page.Cursor, System.Globalization.CultureInfo.InvariantCulture);
        var rows = Journal.Where(e => e.ReceivedTime >= query.From && e.ReceivedTime < query.To && (query.MinSeverity is null || e.Severity >= query.MinSeverity)
                && (query.Categories is null || query.Categories.Contains(e.Category))
                && (query.Kinds is null || query.Kinds.Any(k => k.EndsWith('*') ? e.Kind.StartsWith(k[..^1], StringComparison.Ordinal) : e.Kind == k)))
            .OrderByDescending(e => e.ReceivedTime).ToList();
        var next = from + page.Limit;
        return Task.FromResult<Result<Page<JournalEvent>>>(new Page<JournalEvent>([.. rows.Skip(from).Take(page.Limit)],
            next < rows.Count ? next.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
    }

    public Task<Result<IReadOnlyList<HistoryEventStatsRow>>> StatsAsync(ICurrentUser reader, EventQuery query, string? period, string timeZone, IReadOnlyList<HistoryEventGroup> groupBy, int limit,
        CancellationToken ct)
    {
        lock (Stats)
        {
            Stats.Add((reader, query, period, timeZone, groupBy));
        }

        return Task.FromResult(Result.Success(Rows));
    }
}

internal static class R
{
    /// <summary>An answer that never comes; <paramref name="asked"/> is set when the source waits.</summary>
    public static Func<IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<Result<DataSet>>> Never(TaskCompletionSource? asked = null) => async (_, ct) =>
    {
        asked?.TrySetResult();
        return await new TaskCompletionSource<Result<DataSet>>().Task.WaitAsync(ct).ConfigureAwait(false);
    };

    public static readonly DateTimeOffset Now = new(2026, 12, 24, 20, 0, 0, TimeSpan.Zero);

    public static readonly IReadOnlyList<DataColumn> Columns =
    [
        new("period", DataType.Date), new("source", DataType.Text), new("band", DataType.Term, ["alarms.bands.critical", "alarms.bands.high", "alarms.bands.low"]),
        new("raised", DataType.WholeNumber), new("closed", DataType.WholeNumber), new("acknowledgeMean", DataType.Duration),
    ];

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    public static LocalizedName Text(string text, string? fr = null, string? ar = null)
    {
        var translations = new Dictionary<string, string>();
        if (fr is not null)
        {
            translations["fr"] = fr;
        }

        if (ar is not null)
        {
            translations["ar"] = ar;
        }

        return new LocalizedName(text, translations);
    }

    public static DataBinding Data(string source = "test", string arguments = """{"range":"{{param.range}}"}""") =>
        new(source, Json(arguments).EnumerateObject().ToDictionary(m => m.Name, m => m.Value));

    public static ReportTemplate Template(params ReportBlock[] blocks) => new("site.test", Text("Test report", "Rapport de test", "تقرير تجريبي"), null,
        [
            new("range", ParameterKind.TimeRange, Text("Period", "Période", "الفترة"), Json("""{"relative":"previousDays:7"}"""), Required: true),
            new("note", ParameterKind.Text, Text("Note")),
        ], blocks, new PageSetup());

    public static ReportExecutor Executor(IReadOnlyList<IReportDataSource> sources, TestClock? clock = null, IOpeningHours? hours = null)
    {
        var catalogue = new DataSourceCatalogue(sources);
        return new ReportExecutor(catalogue, new TemplateValidator(catalogue), new Names(), new ReportTexts(), clock ?? new TestClock(Now), hours);
    }

    public static async Task<string> HtmlAsync(ReportTemplate template, FakeSource source, string culture = "en", string timeZone = "Europe/Paris", string parameters = "{}", int rows = 200)
    {
        var request = new ReportRequest(template, Json(parameters).EnumerateObject().ToDictionary(m => m.Name, m => m.Value), culture, timeZone, rows);
        var result = await Executor([source]).RunAsync(request, new Reader(), Ct);
        return result.TryGetValue(out var data, out var error) ? new HtmlRenderer(new ReportTexts()).Render(data, Ct) : throw new InvalidOperationException(error.ToString());
    }

    /// <summary>Compares with <c>Golden/&lt;name&gt;</c>; <c>UPDATE_GOLDEN=1</c> writes it instead: look at it before you commit it.</summary>
    public static void Golden(string name, string actual, [CallerFilePath] string here = "")
    {
        actual = actual.ReplaceLineEndings("\n");
        if (Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1")
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(here)!, "Golden", name), actual);
            return;
        }

        var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", name)).ReplaceLineEndings("\n");
        actual.ShouldBe(expected);
    }
}
