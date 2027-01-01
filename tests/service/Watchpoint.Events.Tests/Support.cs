using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Events.Internal.Live;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Ids;
using Watchpoint.Testing.Time;
using EventCategory = Watchpoint.History.Contracts.EventCategory;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Events.Tests;

/// <summary>An event log writer that keeps what is appended.</summary>
internal sealed class RecordingLog : IEventLogWriter
{
    public List<LogEnvelope> Device { get; } = [];

    public List<(LogStream Stream, LogEnvelope Record)> Global { get; } = [];

    public ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, CancellationToken ct)
    {
        Device.AddRange(records);
        return ValueTask.FromResult<IReadOnlyList<long>>([.. records.Select((_, i) => (long)i)]);
    }

    public ValueTask<long> AppendGlobalAsync(LogStream stream, LogEnvelope record, CancellationToken ct)
    {
        Global.Add((stream, record));
        return ValueTask.FromResult(1L);
    }
}

/// <summary>History queries answered from a list; remembers the last query.</summary>
internal sealed class FakeHistory : IHistoryQueries
{
    public List<Watchpoint.History.Contracts.JournalEvent> Events { get; } = [];

    public Watchpoint.History.Contracts.EventQuery? LastQuery { get; private set; }

    public int Calls { get; private set; }

    /// <summary>Gets or sets what happens while the history is asked.</summary>
    public Action? OnQuery { get; set; }

    public Task<Result<Page<Watchpoint.History.Contracts.JournalEvent>>> QueryEventsAsync(Watchpoint.History.Contracts.EventQuery query, PageRequest page, CancellationToken ct)
    {
        Calls++;
        LastQuery = query;
        OnQuery?.Invoke();
        var offset = page.Cursor is null ? 0 : int.Parse(page.Cursor, System.Globalization.CultureInfo.InvariantCulture);
        var rows = Events.Where(e => e.ReceivedTime >= query.From && e.ReceivedTime < query.To).Skip(offset).Take(page.Limit).ToList();
        var next = offset + rows.Count < Events.Count(e => e.ReceivedTime >= query.From && e.ReceivedTime < query.To)
            ? (offset + rows.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
        return Task.FromResult<Result<Page<Watchpoint.History.Contracts.JournalEvent>>>(new Page<Watchpoint.History.Contracts.JournalEvent>(rows, next));
    }

    public Task<Result<IReadOnlyList<AlarmTimelineEntry>>> GetAlarmTimelineAsync(AlarmId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<Page<AlarmHistoryRow>>> QueryAlarmsAsync(AlarmHistoryQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<Page<CommandHistoryRow>>> QueryCommandsAsync(CommandHistoryQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<SeriesPoint>>> QuerySeriesAsync(SeriesQuery query, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<Watchpoint.Storage.Contracts.HistoryAlarmStatsRow>>> QueryAlarmStatsAsync(AlarmStatsQuery query, CancellationToken ct) => throw new NotSupportedException();

    public EventStatsQuery? Stats { get; private set; }

    public Task<Result<IReadOnlyList<Watchpoint.Storage.Contracts.HistoryEventStatsRow>>> QueryEventStatsAsync(EventStatsQuery query, CancellationToken ct)
    {
        Stats = query;
        return Task.FromResult<Result<IReadOnlyList<Watchpoint.Storage.Contracts.HistoryEventStatsRow>>>(new List<Watchpoint.Storage.Contracts.HistoryEventStatsRow>());
    }

    public Task<Result<IReadOnlyList<BucketCount>>> CountAsync(CountQuery query, CancellationToken ct) => throw new NotSupportedException();
}

internal sealed class FakeScope(bool everything, params DeviceId[] devices) : Watchpoint.Api.Contracts.IVisibleScope
{
    public bool IsEverything => everything;

    public IReadOnlySet<DeviceId>? Devices => everything ? null : devices.ToHashSet();
}

internal sealed class FakeServers : IServerAvailability
{
    public HashSet<DeviceId> Unavailable { get; } = [];

    public HashSet<Guid> Gone { get; } = [];

    public bool? IsServerUnavailable(Guid entity) => Gone.Contains(entity) ? null : Unavailable.Contains(DeviceId.From(entity));
}

internal sealed class FakeStates : Watchpoint.State.Contracts.IPartitionStates
{
    private readonly List<Watchpoint.State.Contracts.DeviceState> _states = [];

    /// <summary>The devices whose server is away in the state that was read back.</summary>
    public HashSet<Guid> ServerAway { get; } = [];

    /// <summary>The state of a device and what its last events said, in their order.</summary>
    public void Add(Guid entity, Connectivity connectivity, string[] faults, DateTimeOffset since, params (string Path, DateTimeOffset At)[] told) => _states.Add(new(
        entity, Watchpoint.State.Contracts.EntityKind.Device, T.DoorType, new Dictionary<PropertyPath, Watchpoint.State.Contracts.PropertyState>(),
        new(connectivity, faults, null, since, since), null!, false,
        told.Select((t, i) => new Watchpoint.State.Contracts.LastEvent(EventPath.FromTrusted(t.Path), t.At, Severity.Normal, i + 1)).ToDictionary(e => e.Path), 1, since));

    public IEnumerable<Watchpoint.State.Contracts.DeviceState> OfPartition(int partition) => _states.Where(s => Partitioning.Of(s.EntityId) == partition)
        .Select(s => s with { ServerUnavailable = ServerAway.Contains(s.EntityId) });
}

internal sealed class FakeSources : IEventSourceResolver
{
    public Dictionary<DeviceId, ResolvedSource> Devices { get; } = [];

    public ResolvedSource? ForDevice(DeviceId device) => Devices.GetValueOrDefault(device);

    public ResolvedSource? ForServer(ServerId server) => null;
}

internal sealed class FakeCatalog : ITypeCatalog
{
    public Dictionary<TypeRef, DeviceTypeDefinition> Types { get; } = [];

    public long Revision => 1;

    public event EventHandler<CatalogChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public Result<DeviceTypeDefinition> Get(TypeRef type) =>
        Types.TryGetValue(type, out var found) ? found : Error.Create(ErrorKind.NotFound, "model.type.not_found");

    public Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) => throw new NotSupportedException();

    public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => [.. Types.Values];

    public Result<CapabilityDefinition> GetCapability(CapabilityId id, SemVersion version) => throw new NotSupportedException();

    public Task<Result<CatalogChange>> RegisterPackageAsync(PackageId package, SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Result> UnregisterPackageAsync(PackageId package, SemVersion packageVersion, CancellationToken ct) => throw new NotSupportedException();
}

internal static class T
{
    public static readonly DeviceId Door = TestIds.Device(1);
    public static readonly DeviceId Door2 = TestIds.Device(2);
    public static readonly ServerId Server = TestIds.Server(1);
    public static readonly LocationId Floor = TestIds.Location(101);
    public static readonly LocationId Root = TestIds.Location(100);
    public static readonly DateTimeOffset Now = TestClock.DefaultStart;
    public static readonly TypeRef DoorType = new(TypeId.FromTrusted("ac.door"), new SemVersion(1, 0, 0));

    public static ILogRecordTypeRegistry Registry()
    {
        var services = new ServiceCollection();
        services.AddWatchpointPipeline(new ConfigurationBuilder().Build());
        var registry = services.BuildServiceProvider().GetRequiredService<ILogRecordTypeRegistry>();
        Watchpoint.History.Internal.HistoryJson.RegisterKinds(registry);
        return registry;
    }

    /// <summary>The door type with one event.</summary>
    public static DeviceTypeDefinition Type(string path, params string[] personal)
    {
        var noFields = Schema("""{"type":"object","properties":{}}""");
        var declared = EventPath.FromTrusted(path);
        return new DeviceTypeDefinition
        {
            Ref = DoorType, Role = TypeRole.Device, Category = Category.Generic, Source = "standard", Lineage = [DoorType],
            Capabilities = new Dictionary<CapabilityId, CapabilityUseDefinition>(), Properties = new Dictionary<PropertyPath, PropertyDefinition>(),
            Commands = new Dictionary<CommandPath, CommandDefinition>(),
            Events = new Dictionary<EventPath, EventDefinition> { [declared] = new(declared, Severity.Warning, noFields, personal) },
            Attributes = noFields, AllowedChildTypes = [], LicenceClass = LicenceClass.Full, Display = new TypeDisplay("door", "ac.door", "health.connectivity"),
            StateOverrides = [], DefaultAlarmRules = [], DefaultLinks = [],
        };
    }

    public static ParameterSchema Schema(string json) => new(JsonDocument.Parse(json).RootElement);

    public static ParameterSchema TextSchema { get; } = Schema("""{"type":"object","properties":{"user":{"type":"string"}},"required":["user"]}""");

    public static EventSource Source(DeviceId device = default, string name = "Main door") =>
        new((device == default ? Door : device).Value, false, name, "ac.door", Floor, ["Site", "Floor 1"], Server, ["entrance"]) { LocationPath = [Root, Floor] };

    public static JournalEvent Event(
        string kind = "doorPosition.forced", EventCategory category = EventCategory.Device, Severity severity = Severity.Warning,
        EventSource? source = null, DateTimeOffset? time = null, IReadOnlyDictionary<string, WpValue>? payload = null, IReadOnlyList<string>? personal = null) =>
        new(Guid.CreateVersion7(), 1, kind, category, severity, null, time ?? Now, source, RecordOrigin.System, payload ?? new Dictionary<string, WpValue>(),
            Message.Of("events." + kind + ".title"), RecordCorrelation.None, personal ?? []);

    public static Watchpoint.History.Contracts.JournalEvent Row(
        string kind = "doorPosition.forced", EventCategory category = EventCategory.Device, DateTimeOffset? time = null, bool source = true, string payload = "{}", string? personal = null)
    {
        var id = Guid.CreateVersion7(time ?? Now);
        return new Watchpoint.History.Contracts.JournalEvent(
            id, 5, kind, category, Severity.Warning, null, time ?? Now,
            source ? new JournalEventSource(Door.Value, false, "Main door", "ac.door", Floor.Value, ["Site", "Floor 1"], Server.Value, ["entrance"]) : null,
            RecordOrigin.System, JsonDocument.Parse(payload).RootElement, personal is null ? null : JsonDocument.Parse(personal).RootElement,
            "capabilities.doorPosition.events.forced.title", JsonDocument.Parse("""{"device":{"k":"str","v":"Main door"}}""").RootElement, RecordCorrelation.None);
    }

    public static LogRecord Health(ILogRecordTypeRegistry registry, DeviceId? device, ServerId? server, Connectivity connectivity, string[]? faults = null, string? reason = null, int minute = 0)
    {
        var body = new HealthRecordBody(connectivity, faults ?? [], reason);
        var p = device is { } d ? Partitioning.Of(d) : Partitioning.Of(server!.Value);
        var envelope = new LogEnvelope(
            Guid.CreateVersion7(), RecordKinds.Health, Now.AddMinutes(minute), null, p, device, device is null ? server : null, RecordOrigin.System, RecordCorrelation.None,
            registry.SerializeBody(RecordKinds.Health, body));
        return new LogRecord(minute + 1, envelope);
    }

    public static (string Path, EventRecordBody Body) Derived(ILogRecordTypeRegistry registry, LogEnvelope e)
    {
        var body = registry.DeserializeBody<EventRecordBody>(e.Kind, e.Body);
        return (body.Path, body);
    }
}
