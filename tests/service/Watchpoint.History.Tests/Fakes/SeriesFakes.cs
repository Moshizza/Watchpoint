using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Tests.Fakes;

/// <summary>Answers the same points for every series and remembers what was asked.</summary>
internal sealed class SeriesHistory : IHistoryQueries
{
    public List<SeriesQuery> Asked { get; } = [];

    public IReadOnlyList<SeriesPoint> Points { get; set; } = [];

    /// <summary>What a query waits for before it answers.</summary>
    public Func<CancellationToken, Task> Before { get; set; } = _ => Task.CompletedTask;

    public async Task<Result<IReadOnlyList<SeriesPoint>>> QuerySeriesAsync(SeriesQuery query, CancellationToken ct)
    {
        lock (Asked)
        {
            Asked.Add(query);
        }

        await Before(ct);
        return Result.Success(Points);
    }

    public Task<Result<Page<JournalEvent>>> QueryEventsAsync(EventQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<AlarmTimelineEntry>>> GetAlarmTimelineAsync(AlarmId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<Page<AlarmHistoryRow>>> QueryAlarmsAsync(AlarmHistoryQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<Page<CommandHistoryRow>>> QueryCommandsAsync(CommandHistoryQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<HistoryAlarmStatsRow>>> QueryAlarmStatsAsync(AlarmStatsQuery query, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<HistoryEventStatsRow>>> QueryEventStatsAsync(EventStatsQuery query, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<BucketCount>>> CountAsync(CountQuery query, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>A reader whose history right covers the devices given.</summary>
internal sealed class SeriesUser(params DeviceId[] devices) : ICurrentUser, IVisibleScope
{
    public bool IsEverything => false;

    public IReadOnlySet<DeviceId>? Devices { get; } = devices.ToHashSet();

    public bool IsAuthenticated => true;

    public UserId UserId => default;

    public SessionId SessionId => default;

    public ClientKind ClientKind { get; init; }

    public bool IsAdministrator => false;

    public string Language => "en";

    public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

    public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(this);
}

/// <summary>Knows the two doors of the harness; only <see cref="GetDevice"/> works.</summary>
internal sealed class SeriesRegistry : IRegistryReader
{
    public long Revision => 1;

    public Site Site => throw new NotSupportedException();

    public event EventHandler<RegistryChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public Result<Device> GetDevice(DeviceId id) => id == HistoryHarness.Door || id == HistoryHarness.Door2
        ? new Device(id, HistoryHarness.DoorType, HistoryHarness.Server, null, "door", null, "Door", default, [], new Dictionary<string, Kernel.Values.WpValue>(),
            new Dictionary<CustomFieldId, Kernel.Values.WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 0)
        : Error.Create(ErrorKind.NotFound, "registry.device.not_found");

    public Result<Location> GetLocation(LocationId id) => throw new NotSupportedException();

    public IReadOnlyList<Location> GetLocationTree() => throw new NotSupportedException();

    public IReadOnlyList<Location> GetAncestors(LocationId id) => throw new NotSupportedException();

    public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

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
}
