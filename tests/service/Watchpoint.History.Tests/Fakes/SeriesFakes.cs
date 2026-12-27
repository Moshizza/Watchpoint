using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Queries;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Tests.Fakes;

/// <summary>Answers the same points for every series and remembers what was asked.</summary>
internal sealed class SeriesHistory : IHistoryQueries, IKnownValues
{
    public List<SeriesQuery> Asked { get; } = [];

    public IReadOnlyList<SeriesPoint> Points { get; set; } = [];

    public List<HistoryKnownRequest> KnownAsked { get; } = [];

    public HistoryKnown Known { get; set; } = new([], [], null);

    public Task<Result<HistoryKnown>> QueryKnownAsync(HistoryKnownRequest request, CancellationToken ct)
    {
        KnownAsked.Add(request);
        return Task.FromResult(Result.Success(Known));
    }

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

/// <summary>Knows the two doors of the harness; their server and the one above; what else there is does not work.</summary>
internal sealed class SeriesRegistry : IRegistryReader
{
    public long Revision { get; set; } = 1;

    public IReadOnlyList<DeviceId> Disabled { get; set; } = [];

    public IReadOnlyList<DeviceId> Deleted { get; set; } = [];

    /// <summary>The server of the doors, and the connection of <see cref="HistoryHarness.Server"/>.</summary>
    public ServerId Server { get; set; } = HistoryHarness.Server;

    public ConnectionId Connection { get; set; }

    public Site Site => throw new NotSupportedException();

    public event EventHandler<RegistryChangedEventArgs>? Changed;

    /// <summary>How often all devices were read.</summary>
    public int Compared { get; private set; }

    public void Change()
    {
        Revision++;
        Changed?.Invoke(this, null!);
    }

    public Result<Device> GetDevice(DeviceId id) => id == HistoryHarness.Door || id == HistoryHarness.Door2
        ? new Device(id, HistoryHarness.DoorType, HistoryHarness.Server, null, "door", null, "Door", default, [], new Dictionary<string, Kernel.Values.WpValue>(),
            new Dictionary<CustomFieldId, Kernel.Values.WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 0)
        : Error.Create(ErrorKind.NotFound, "registry.device.not_found");

    public Result<Location> GetLocation(LocationId id) => throw new NotSupportedException();

    public IReadOnlyList<Location> GetLocationTree() => throw new NotSupportedException();

    public IReadOnlyList<Location> GetAncestors(LocationId id) => throw new NotSupportedException();

    /// <summary>The server above the server of the doors.</summary>
    public static ServerId Above { get; } = Watchpoint.Testing.Ids.TestIds.Server(9);

    public Result<Server> GetServer(ServerId id) => id == HistoryHarness.Server || id == Above
        ? ServerOf(id, id == Above ? null : Above)
        : Error.Create(ErrorKind.NotFound, "registry.server.not_found");

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) => throw new NotSupportedException();

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => throw new NotSupportedException();

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => throw new NotSupportedException();

    public Result<DeviceLink> GetLink(LinkId id) => throw new NotSupportedException();

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page)
    {
        Compared++;
        return new([.. new[] { HistoryHarness.Door, HistoryHarness.Door2 }.Except(Deleted).Select(d => GetDevice(d).Value with { ServerId = Server, Enabled = !Disabled.Contains(d) })], null);
    }

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => new([GetServer(HistoryHarness.Server).Value with { ConnectionId = Connection }, GetServer(Above).Value], null);

    public IReadOnlyList<Tag> GetTags() => throw new NotSupportedException();

    public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => throw new NotSupportedException();

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();

    private static Server ServerOf(ServerId id, ServerId? parent) => new(
        id, HistoryHarness.DoorType, default, parent, "server", null, "Server", default, [], new Dictionary<string, Kernel.Values.WpValue>(), true, false, 0);
}
