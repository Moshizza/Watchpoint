using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Documents;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Scripting.Tests.Objects;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>A gateway with the real schemas and the real type library over a small site: a place with two buildings, doors and a camera.</summary>
internal sealed class SiteHarness : IDisposable
{
    private readonly ServiceProvider _library;

    public SiteHarness(params IScriptApiArea[] more)
    {
        // The catalogue never reaches the database for the standard library: the storage is registered, not connected.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = "localhost",
            ["Database:Databases:default:Name"] = "unused",
            ["Database:Databases:default:Username"] = "unused",
            ["Database:Databases:default:PasswordDev"] = "unused",
            ["Database:Databases:default:Tls"] = "Disable",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWatchpointStorage(configuration, isDevelopment: true);
        services.AddSingleton(TimeProvider.System);
        services.AddWatchpointModel();
        _library = services.BuildServiceProvider();
        var types = Types = new WithHolder(_library.GetRequiredService<ITypeCatalog>());
        Registry = new FakeRegistry(types);
        Root = Registry.AddLocation("Site", null);
        BuildingA = Registry.AddLocation("Building A", Root);
        BuildingB = Registry.AddLocation("Building B", Root);
        FloorA = Registry.AddLocation("Floor 1", BuildingA);
        FloorB = Registry.AddLocation("Floor 1", BuildingB);
        DoorA = Registry.Add("ac.door", "Main entrance", FloorA);
        DoorB = Registry.Add("ac.door", "Back door", FloorB);
        Camera = Registry.Add("video.camera", "Camera 1", FloorA);
        Registry.Links.Add(new DeviceLink(LinkId.New(), LinkKind.CameraViews, Camera, DoorA, 1));
        Robot = Users.Add(UserKind.Script);
        States = new FakeStates(Registry);
        var names = new SiteNames(Registry);
        Gateway = new ScriptApiGateway(
            [new DevicesArea(Registry, States, History, types, new PersonalData(types), names, new Selectors(names, types), Time), new TimeArea(Calendars, Registry, Time),
                new CommandsArea(Commands, Commands, Registry, names, new Selectors(names, types), new ScriptErrorTexts(), Time),
                new AlarmsArea(Alarms, Alarms, Alarms, names, new FakeTitles(), Time, AlarmLog), new EventsArea(Events, Time, EventLog), .. more.Length > 0 ? more : [new StorageArea(Storage), new HttpArea(Scripts, Targets, Time, NullLogger<HttpArea>.Instance, Vault)]],
            new ScriptSchemas(), new CallRates(Time), new ScriptErrorTexts(), Users, Rights, Time, NullLogger.Instance);
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public Guid Script { get; } = Guid.NewGuid();

    public UserId Robot { get; }

    public LocationId Root { get; }

    public LocationId BuildingA { get; }

    public LocationId BuildingB { get; }

    public LocationId FloorA { get; }

    public LocationId FloorB { get; }

    public DeviceId DoorA { get; }

    public DeviceId DoorB { get; }

    public DeviceId Camera { get; }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));

    public FakeRegistry Registry { get; }

    public ITypeCatalog Types { get; }

    public FakeStates States { get; }

    public FakeUsers Users { get; } = new();

    public FakeRights Rights { get; } = new();

    public FakeCalendars Calendars { get; } = new();

    public FakeHistory History { get; } = new();

    public FakeStorage Storage { get; } = new();

    public FakeScripts Scripts { get; } = new();

    public FakeCommands Commands { get; } = new();

    public FakeAlarms Alarms { get; } = new();

    public FakeLogger<AlarmsArea> AlarmLog { get; } = new();

    public FakeEvents Events { get; } = new();

    public FakeLogger<EventsArea> EventLog { get; } = new();

    public FakeTargets Targets { get; } = new();

    public FakeVault Vault { get; } = new();

    /// <summary>Gets the HTTP entries of the script.</summary>
    public List<Guid> HttpEndpoints { get; } = [];

    /// <summary>Gets the events the script declares.</summary>
    public List<SystemEventDefinition> EventTypes { get; } = [];

    public ScriptApiGateway Gateway { get; }

    public Task<Result<string>> CallAsync(string method, string arguments, UserId? identity = null) =>
        Gateway.DispatchAsync(new ScriptApiCall(Script, "doors", 1, identity ?? Robot, "1", method, arguments) { HttpEndpoints = [.. HttpEndpoints], EventTypes = [.. EventTypes] }, Ct);

    public Task<Result<string>> DispatchAsync(ScriptApiCall call) => Gateway.DispatchAsync(call, Ct);

    /// <summary>The answer of a call that has to work.</summary>
    public async Task<JsonElement> AnswerAsync(string method, params object?[] arguments)
    {
        var answer = await CallAsync(method, JsonSerializer.Serialize(arguments));
        return answer.IsSuccess ? JsonDocument.Parse(answer.Value).RootElement : throw new InvalidOperationException(answer.Error.Code.Value + " " + answer.Error.DeveloperDetail);
    }

    public async Task<Error> RefusalAsync(string method, params object?[] arguments)
    {
        var answer = await CallAsync(method, JsonSerializer.Serialize(arguments));
        return answer.IsSuccess ? throw new InvalidOperationException("It was answered: " + answer.Value) : answer.Error;
    }

    public void Dispose() => _library.Dispose();
}

/// <summary>The standard types, with doors that know who came last: no standard type has a personal property.</summary>
internal sealed class WithHolder(ITypeCatalog types) : ITypeCatalog
{
    public static readonly PropertyPath Holder = PropertyPath.FromTrusted("accessEvents.holderName");

    public event EventHandler<CatalogChangedEventArgs>? Changed
    {
        add => types.Changed += value;
        remove => types.Changed -= value;
    }

    public long Revision => types.Revision;

    public Result<DeviceTypeDefinition> Get(TypeRef type) => types.Get(type).Map(Add);

    public Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) => types.GetLatest(id, major).Map(Add);

    public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => [.. types.List(query).Select(Add)];

    public Result<CapabilityDefinition> GetCapability(CapabilityId id, SemVersion version) => types.GetCapability(id, version);

    public Task<Result<CatalogChange>> RegisterPackageAsync(
        PackageId package, SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UnregisterPackageAsync(PackageId package, SemVersion packageVersion, CancellationToken ct) => throw new NotSupportedException();

    private static DeviceTypeDefinition Add(DeviceTypeDefinition type) => type.Ref.Id.Value != "ac.door" ? type : type with
    {
        Properties = new Dictionary<PropertyPath, PropertyDefinition>(type.Properties) { [Holder] = type.Properties.Values.First(p => p.ValueType == "enum") with { Path = Holder, ValueType = "string" } },
    };
}

/// <summary>What each identity sees; without an entry nothing.</summary>
internal sealed class FakeRights : IPermissionEvaluator
{
    public ConcurrentDictionary<(UserId User, string Permission), IVisibleScope> Scopes { get; } = new();

    public void See(UserId user, params DeviceId[] devices) => Grant(user, "operate.devices.view", devices);

    public void Grant(UserId user, string permission, params DeviceId[] devices) => Scopes[(user, permission)] = new Some(devices.ToHashSet(), new HashSet<LocationId>());

    public void GrantAll(UserId user, string permission) => Scopes[(user, permission)] = EverythingScope.Instance;

    public ValueTask<bool> HasPermissionAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(Scopes.ContainsKey((user.UserId, permission.Value)));

    public ValueTask<IVisibleScope> GetVisibleScopeAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) =>
        ValueTask.FromResult(Scopes.GetValueOrDefault((user.UserId, permission.Value)) ?? new Some(new HashSet<DeviceId>(), new HashSet<LocationId>()));

    internal sealed record Some(IReadOnlySet<DeviceId>? Devices, IReadOnlySet<LocationId>? Locations) : IVisibleScope
    {
        public bool IsEverything => false;
    }
}

internal sealed class FakeHistory : IPropertyHistory
{
    public List<(UserId Reader, SeriesQuery Query)> Asked { get; } = [];

    public Result<IReadOnlyList<SeriesPoint>> Answer { get; set; } = Array.Empty<SeriesPoint>();

    public Task<Result<IReadOnlyList<SeriesPoint>>> ReadAsync(ICurrentUser reader, SeriesQuery query, CancellationToken ct)
    {
        Asked.Add((reader.UserId, query));
        return Task.FromResult(Answer);
    }
}

/// <summary>What scripts keep, in memory; how the database does it is tested with one (SCR-I-008).</summary>
internal sealed class FakeStorage : IScriptStorage
{
    public Dictionary<(Guid Script, string Key), string> Values { get; } = [];

    public bool Full { get; set; }

    public Task<string?> GetAsync(Guid script, string key, CancellationToken ct) => Task.FromResult(Values.GetValueOrDefault((script, key)));

    public Task<bool> SetAsync(Guid script, string key, string value, CancellationToken ct)
    {
        if (!Full)
        {
            Values[(script, key)] = value;
        }

        return Task.FromResult(!Full);
    }

    public Task DeleteAsync(Guid script, string key, CancellationToken ct) => Task.FromResult(Values.Remove((script, key)));

    public Task<IReadOnlyList<string>> ListAsync(Guid script, string prefix, string? after, int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(
        [.. Values.Keys.Where(k => k.Script == script).Select(k => k.Key).Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && string.CompareOrdinal(k, after) > 0).Order(StringComparer.Ordinal).Take(max)]);
}

/// <summary>What is refused besides what never is allowed.</summary>
internal sealed class FakeTargets : IScriptHttpTargets
{
    public Func<System.Net.IPEndPoint, bool> Refused { get; set; } = _ => false;

    public Task<Func<System.Net.IPEndPoint, bool>> RefusedAsync(CancellationToken ct) => Task.FromResult(Refused);
}

internal sealed class FakeCalendars : IScriptCalendars
{
    public Dictionary<string, bool> Active { get; } = [];

    public bool Exists(string key) => Active.ContainsKey(key);

    public bool IsActive(string key, DateTimeOffset at) => Active[key];
}

internal sealed class FakeUsers : IUserDirectory
{
    private readonly Dictionary<UserId, User> _users = [];

#pragma warning disable CS0067 // never raised: nothing here follows user changes
    public event EventHandler<UserChangedEventArgs>? Changed;
#pragma warning restore CS0067

    public UserId Add(UserKind kind, string language = "en")
    {
        var id = UserId.New();
        _users[id] = new User(id, "robot", "robot", null, null, language, null, kind, true, false, AuthSource.None, null, null, null, null, new HashSet<ClientKind>(), [],
            SessionPolicy.Default, MfaPolicy.Inherit, null, false, null, null, 1);
        return id;
    }

    public void Change(UserId id, Func<User, User> change) => _users[id] = change(_users[id]);

    public Result<User> Get(UserId id) => _users.TryGetValue(id, out var u) ? u : Error.NotFound("identity.user.not_found", ("id", id));

    public Result<User> FindByLogin(string login) => throw new NotSupportedException();

    public Page<User> Query(UserQuery query, PageRequest page) => throw new NotSupportedException();

    public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, Identity.Contracts.ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, Identity.Contracts.ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(UserId id, Identity.Contracts.ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, Identity.Contracts.ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
}

internal sealed class FakeRegistry(ITypeCatalog types) : IRegistryReader, IRegistryWriter
{
    private readonly Dictionary<DeviceId, Device> _devices = [];
    private readonly Dictionary<LocationId, Location> _locations = [];
    private readonly Dictionary<ServerId, Server> _servers = [];

#pragma warning disable CS0067 // never raised: readers look at the revision
    public event EventHandler<RegistryChangedEventArgs>? Changed;
#pragma warning restore CS0067

    public long Revision { get; private set; }

    public Site Site { get; set; } = new(SiteId.New(), LocalizedName.Of("Site"), "Europe/Paris", 1);

    public List<DeviceLink> Links { get; } = [];

    public List<Tag> Tags { get; } = [new(TagId.New(), TagFamilyId.New(), "fire", LocalizedName.Of("Fire"), null, 1)];

    public int Queries { get; private set; }

    /// <summary>Gets what was written, with its origin.</summary>
    public List<(RegistryChangeBatch Batch, Registry.Contracts.ChangeContext Context)> Written { get; } = [];

    /// <summary>Gets or sets what happens before a batch is written.</summary>
    public Func<Error?> Refusing { get; set; } = () => null;

    public Task<Result> ApplyAsync(RegistryChangeBatch batch, Registry.Contracts.ChangeContext context, CancellationToken ct = default)
    {
        if (Refusing() is { } refused)
        {
            return Task.FromResult(Result.Failure(refused));
        }

        foreach (var change in batch.Changes)
        {
            switch (change)
            {
                case RegistryChange.UpsertServer c when c.ExpectedVersion == (_servers.GetValueOrDefault(c.Server.Id)?.Version ?? 0):
                    _servers[c.Server.Id] = c.Server with { Version = c.Server.Version + 1 };
                    break;
                case RegistryChange.UpsertDevice c when c.ExpectedVersion == (_devices.GetValueOrDefault(c.Device.Id)?.Version ?? 0):
                    _devices[c.Device.Id] = c.Device with { Version = c.Device.Version + 1 };
                    break;
                case RegistryChange.DeleteDevice c:
                    _devices.Remove(c.Id);
                    break;
                case RegistryChange.DeleteServer c:
                    _servers.Remove(c.Id);
                    _devices.Values.Where(d => d.ServerId == c.Id).ToList().ForEach(d => _devices.Remove(d.Id));
                    break;
                default:
                    return Task.FromResult(Result.Failure(RegistryErrors.VersionConflict("registry.device", "?", 1, 0)));
            }
        }

        Written.Add((batch, context));
        Revision++;
        return Task.FromResult(Result.Success());
    }

    public LocationId AddLocation(string name, LocationId? parent)
    {
        var id = LocationId.New();
        _locations[id] = new Location(id, parent, LocalizedName.Of(name), LocationKind.Building, name, 0, null, null, null, 0, 1);
        return id;
    }

    public DeviceId Add(string type, string name, LocationId location)
    {
        var id = DeviceId.New();
        _devices[id] = new Device(id, types.GetLatest(TypeId.FromTrusted(type), 1).Value.Ref, ServerId.New(), null, "n", LocalizedName.Of(name), "vendor", location, [], new Dictionary<string, WpValue>(),
            new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, DateTimeOffset.UnixEpoch, 1);
        Revision++;
        return id;
    }

    public void Change(DeviceId id, Func<Device, Device> change)
    {
        _devices[id] = change(_devices[id]);
        Revision++;
    }

    public Result<Device> GetDevice(DeviceId id) => _devices.TryGetValue(id, out var d) ? d : Error.NotFound("registry.device.not_found");

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page)
    {
        Queries++;
        var found = _devices.Values.Where(d => query.Ids?.Contains(d.Id) != false && query.Servers?.Contains(d.ServerId) != false && query.Within?.Contains(d.Id) != false
                && query.LocationsSubtree?.Any(l => l == d.LocationId || GetAncestors(d.LocationId).Any(a => a.Id == l)) != false
                && query.Types?.Any(types.Get(d.Type).Value.IsA) != false && query.Categories?.Contains(types.Get(d.Type).Value.Category) != false
                && query.TagsAll?.All(d.Tags.Contains) != false && query.TagsAny?.Any(d.Tags.Contains) != false
                && (query.Text is null || (d.DisplayName?.Default ?? d.VendorName).Contains(query.Text, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(d => (d.DisplayName?.Default ?? d.VendorName), StringComparer.Ordinal).ToList();
        var from = page.Cursor is { } c ? int.Parse(c, System.Globalization.CultureInfo.InvariantCulture) : 0;
        return new([.. found.Skip(from).Take(page.Limit)], from + page.Limit < found.Count ? (from + page.Limit).ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    public Result<Location> GetLocation(LocationId id) => _locations.TryGetValue(id, out var location) ? location : Error.NotFound("registry.location.not_found");

    public IReadOnlyList<Location> GetLocationTree() => [.. _locations.Values];

    public IReadOnlyList<Location> GetAncestors(LocationId id) => _locations[id].ParentId is { } parent ? [.. GetAncestors(parent), _locations[parent]] : [];

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) =>
        [.. Links.Where(l => (l.From == device || l.To == device) && (kind is null || l.Kind == kind))];

    public IReadOnlyList<Tag> GetTags() => Tags;

    public DeviceEnrichment GetEnrichment(DeviceId id)
    {
        var device = _devices[id];
        return new DeviceEnrichment(id, (device.DisplayName?.Default ?? device.VendorName), device.ServerId, device.LocationId, string.Empty,
            [.. GetAncestors(device.LocationId).Append(_locations[device.LocationId]).Select(l => l.Name.Default)], [.. device.Tags.Select(t => Tags.First(x => x.Id == t).Key)], device.Type, [], device.Enabled, device.Maintenance);
    }

    public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) =>
        _devices.Values.FirstOrDefault(d => d.ServerId == server && d.NativeId == nativeId) is { } found ? found : Error.NotFound("registry.device.not_found");

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => [.. _servers.Values.Where(s => s.ConnectionId == connection)];

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    public Result<DeviceLink> GetLink(LinkId id) => throw new NotSupportedException();

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => new([.. _servers.Values], null);

    public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => throw new NotSupportedException();
}

internal sealed class FakeStates(FakeRegistry registry) : IStateReader
{
    private readonly Dictionary<Guid, Dictionary<PropertyPath, PropertyState>> _properties = [];

    public long CurrentSequence => 0;

    public bool ServerUnavailable { get; set; }

    public Connectivity Connectivity { get; set; } = Connectivity.Online;

    public void Set(DeviceId device, string path, WpValue value, Quality quality = Quality.Good) =>
        (_properties.TryGetValue(device.Value, out var known) ? known : _properties[device.Value] = [])[PropertyPath.FromTrusted(path)] =
            new PropertyState(PropertyPath.FromTrusted(path), value, quality, null, new DateTimeOffset(2026, 12, 24, 11, 0, 0, TimeSpan.Zero), null, 1, null);

    public Result<DeviceState> Get(Guid entityId) => new DeviceState(
        entityId, EntityKind.Device, registry.GetDevice(DeviceId.From(entityId)).Value.Type, _properties.GetValueOrDefault(entityId) ?? [], new HealthState(Connectivity, [], null, null, null),
        new StateSummary(OverallState.NormalActive, OverallState.NormalActive, null, new Dictionary<PropertyPath, Severity>()), ServerUnavailable, new Dictionary<EventPath, LastEvent>(), 1, DateTimeOffset.UnixEpoch);

    public IReadOnlyList<DeviceState> GetMany(IReadOnlyCollection<Guid> entityIds) => throw new NotSupportedException();

    public Result<Page<DeviceState>> Query(StateQuery query, PageRequest page) => throw new NotSupportedException();
}
