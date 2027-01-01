using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Commands.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Expressions;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scheduling;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;
using IdentityChangeContext = Watchpoint.Identity.Contracts.ChangeContext;

namespace Watchpoint.Automations.Tests;

/// <summary>A small site with the real type library and the real expression compiler: two doors in building A, one in building B, a zone.</summary>
internal sealed class Harness : IDisposable
{
    private readonly ServiceProvider _library;

    public Harness()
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
        services.AddWatchpointExpressions();
        services.AddWatchpointPipeline(configuration);
        _library = services.BuildServiceProvider();
        var catalog = _library.GetRequiredService<ITypeCatalog>();
        Registry = new FakeRegistry(catalog);
        DoorA1 = Registry.Add("ac.door", BuildingA);
        DoorA2 = Registry.Add("ac.door", BuildingA);
        DoorB = Registry.Add("ac.door", BuildingB);
        ZoneB = Registry.Add("intrusion.zone", BuildingB);
        Robot = Users.Add("Fire robot", UserKind.Script);
        var site = new SiteTypes(Registry, catalog);
        (Site, Expressions) = (site, _library.GetRequiredService<IExpressionCompiler>());
        Compiler = new FlowCompiler(Expressions, site, _library.GetRequiredService<IValueValidator>(), new Times(null));
        Identities = new IdentityCheck(site, Users, Rights, Rights, Time);
        Documents = new AutomationDocuments(Store, Compiler, Identities, Calendars, Starters);
        Uses = new AutomationCalendars(Store, Compiler);
        Records = _library.GetRequiredService<ILogRecordTypeRegistry>();
        AutomationRecords.Register(Records);
        Watchpoint.Commands.Internal.CommandRecordCodec.Register(Records);
        Watchpoint.Commands.Internal.CommandRecordCodec.RegisterGroups(Records);
        States = new FakeStates(catalog, Registry);
        Catalog = new AutomationCatalog(Store, Compiler, NullLogger<AutomationCatalog>.Instance);
        Applier = new AutomationApplier(Store, Uses, Calendars, Catalog, Time);
        Positions = new TriggerPositions();
        var personal = new PersonalValues(new PersonalData(catalog), Rights);
        Devices = new TriggerDevice(Registry, catalog, States, personal);
        Subscriber = new AutomationSubscriber(Catalog, Registry, catalog, States, () => Commands, personal, Calendars, new SiteZone(Registry), Records, Positions,
            NullLogger<AutomationSubscriber>.Instance);
    }

    public static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public UserId Alice { get; } = UserId.New();

    public UserId Robot { get; }

    public LocationId BuildingA { get; } = LocationId.New();

    public LocationId BuildingB { get; } = LocationId.New();

    public DeviceId DoorA1 { get; }

    public DeviceId DoorA2 { get; }

    public DeviceId DoorB { get; }

    public DeviceId ZoneB { get; }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));

    public FakeRegistry Registry { get; }

    public FakeUsers Users { get; } = new();

    public FakeRights Rights { get; } = new();

    public FakeCalendarUsage Calendars { get; } = new();

    public FakeStore Store { get; } = new();

    public FlowCompiler Compiler { get; }

    public IdentityCheck Identities { get; }

    public SiteTypes Site { get; }

    public IExpressionCompiler Expressions { get; }

    public AutomationDocuments Documents { get; }

    public FakeStarters Starters { get; } = new();

    public AutomationCalendars Uses { get; }

    public AutomationApplier Applier { get; }

    public ILogRecordTypeRegistry Records { get; }

    public FakeStates States { get; }

    public FakeCommands Commands { get; } = new();

    public AutomationCatalog Catalog { get; }

    public TriggerPositions Positions { get; }

    public TriggerDevice Devices { get; }

    public AutomationSubscriber Subscriber { get; }

    /// <summary>The fields of an event the type library marks as personal.</summary>
    public IReadOnlyList<string> PersonalFields(string type, string path) =>
        _library.GetRequiredService<ITypeCatalog>().GetLatest(TypeId.FromTrusted(type), 1).Value.Events[EventPath.FromTrusted(path)].PersonalDataFields;

    public ITypeCatalog Types => _library.GetRequiredService<ITypeCatalog>();

    public DeviceTypeDefinition TypeOf(DeviceId device) => _library.GetRequiredService<ITypeCatalog>().Get(Registry.GetDevice(device).Value.Type).Value;

    /// <summary>Puts a document in force, checked as a publish does; with an id, in the place of the version there is.</summary>
    public async Task<AutomationId> PublishAsync(JsonObject document, AutomationId? replaces = null)
    {
        var id = replaces?.Value ?? Guid.NewGuid();
        var content = Element(document);
        Compiler.Compile(id, content, _ => true).Problems.Lines().ShouldBeEmpty();
        Store.Rows[id] = new AutomationRecord { Id = id, Key = document["key"]!.ToString(), Document = content.GetRawText(), Version = (Store.Rows.GetValueOrDefault(id)?.Version ?? 2) + 1, PublishedAt = Time.GetUtcNow() };
        Store.Versions[(id, Store.Rows[id].Version)] = content.GetRawText();
        await Catalog.LoadAsync(Ct);
        return AutomationId.From(id);
    }

    /// <summary>Opens every door of building A when one of them is forced: four steps, no problem.</summary>
    public JsonObject Document() => JsonNode.Parse($$$"""
        {
          "key": "door-forced", "name": { "default": "Door forced", "translations": { "fr": "Porte forcée" } }, "enabled": true, "identity": "{{{Robot.Value}}}",
          "location": "{{{BuildingA.Value}}}",
          "trigger": { "kind": "event", "events": ["doorPosition.forced", "doorPosition.heldOpen"], "scope": { "locationsSubtree": ["{{{BuildingA.Value}}}"] } },
          "concurrency": { "policy": "skipIfRunning", "key": "{{trigger.location}}" },
          "variables": [ { "name": "failures", "type": "int", "initial": 0 }, { "name": "note", "type": "string", "initial": "" } ],
          "nodes": [
            { "id": "unlock", "type": "command", "target": { "selector": { "locationsSubtree": ["{{{BuildingA.Value}}}"], "types": ["ac.door"] } },
              "command": "doorMode.setMode", "arguments": { "mode": "unlocked" }, "await": "completed", "timeout": "PT15S", "onFailure": "continue",
              "outputs": { "failed": "failures" }, "position": { "x": 10, "y": 20 } },
            { "id": "check", "type": "if", "condition": "vars.failures > 0 || steps.unlock.succeeded == 0" },
            { "id": "note", "type": "setVariable", "variable": "note", "value": "trigger.deviceName + ' failed'" },
            { "id": "failed", "type": "end", "status": "failed", "message": "{{vars.note}}: {{vars.failures}}" }
          ],
          "edges": [ { "from": "unlock", "to": "check" }, { "from": "check", "to": "note", "branch": "then" }, { "from": "note", "to": "failed" } ],
          "failurePolicy": "stop",
          "limits": { "maxDuration": "PT10M", "maxSteps": 50 }
        }
        """)!.AsObject();

    /// <summary>The document with a change.</summary>
    public JsonObject Document(Action<JsonObject> change)
    {
        var document = Document();
        change(document);
        return document;
    }

    public static JsonElement Element(JsonNode node)
    {
        using var json = JsonDocument.Parse(node.ToJsonString());
        return json.RootElement.Clone();
    }

    public Compilation Compile(JsonObject document) => Compiler.Compile(Guid.NewGuid(), Element(document), key => Calendars.Known.Contains(key));

    public static DraftEntry Entry(JsonObject? document, EntryOperation operation = EntryOperation.Create, Guid? id = null) =>
        new(Guid.NewGuid(), new ConfigObjectRef(AutomationDocuments.Type, id ?? Guid.NewGuid()), operation, null, document is null ? null : Element(document), DateTimeOffset.UnixEpoch);

    public async Task<IReadOnlyList<Problem>> ValidateAsync(JsonObject document, UserId? actor = null) =>
        await Documents.ValidateAsync(Entry(document), new View(actor ?? Alice), Ct);

    public async Task<bool> StepUpAsync(JsonObject document) => await Documents.RequiresStepUpAsync(Entry(document), new View(Alice), Ct);

    public void Dispose()
    {
        Catalog.Dispose();
        _library.Dispose();
    }

    internal sealed class View(UserId? actor, params DraftEntry[] entries) : IDraftView
    {
        public UserId? Actor => actor;

        public bool IsRollback { get; init; }

        public IReadOnlyCollection<DraftEntry> Entries => entries;

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }
}

/// <summary>Problems as one line each, for comparing them.</summary>
internal static class ProblemText
{
    public static IEnumerable<string> Lines(this IEnumerable<Problem> problems) =>
        problems.Select(Storable).Select(p => $"{(p.Severity == ProblemSeverity.Error ? string.Empty : "warning ")}{p.Code} {p.Path}").Order(StringComparer.Ordinal);

    /// <summary>A draft stores its problems: an argument of another type makes saving the draft fail (CFG §6.1).</summary>
    private static Problem Storable(Problem problem)
    {
        foreach (var (name, value) in problem.Args)
        {
            (value is null or string or int or long or double or decimal or bool or List<string> or List<object?>).ShouldBeTrue($"{problem.Code} {name}: {value?.GetType()}");
        }

        return problem;
    }
}

/// <summary>Rules and procedures that start automations.</summary>
internal sealed class FakeStarters : IAutomationStarters
{
    public List<(AutomationId Automation, AutomationStarter Starter)> All { get; } = [];

    public IReadOnlyList<AutomationStarter> StartersOf(AutomationId automation, IDraftView draft) => [.. All.Where(a => a.Automation == automation).Select(a => a.Starter)];
}

internal static class Rows
{
    public static bool Remove<T>(this ConcurrentDictionary<Guid, T> rows, Guid id) => rows.TryRemove(id, out _);
}

internal sealed class FakeStore : IAutomationStore
{
    /// <summary>Read by engines while a test publishes.</summary>
    public ConcurrentDictionary<Guid, AutomationRecord> Rows { get; } = [];

    public Task<IReadOnlyList<AutomationRecord>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AutomationRecord>>([.. Rows.Values]);

    public Task<AutomationRecord?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(id));

    public Task<IReadOnlyList<AutomationRecord>> FindManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AutomationRecord>>([.. ids.Select(id => Rows.GetValueOrDefault(id)).OfType<AutomationRecord>()]);

    public ConcurrentDictionary<(Guid, long), string> Versions { get; } = [];

    public Task<string?> FindVersionAsync(Guid id, long version, CancellationToken ct) => Task.FromResult(Versions.GetValueOrDefault((id, version)));

    public Task PruneVersionsAsync(DateTimeOffset before, IReadOnlyCollection<(Guid Id, long Version)> used, CancellationToken ct) => Task.CompletedTask;

    public Task WriteAsync(AutomationWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        foreach (var (id, version) in write.Replaced)
        {
            if (Rows[id].Version != version)
            {
                throw new StorageException(StorageErrors.ConcurrencyConflict("test"));
            }

            Rows.Remove(id);
        }

        foreach (var row in write.Written)
        {
            Rows.TryAdd(row.Id, row).ShouldBeTrue();
        }

        return Task.CompletedTask;
    }
}

internal sealed class FakeCalendarUsage : ICalendarUsage, IActiveCalendars
{
    public HashSet<string> Active { get; } = [];

    public bool IsActive(string calendarKey, DateTimeOffset instant) => Active.Contains(calendarKey);

    public HashSet<string> Known { get; } = ["office-hours"];

    public List<string> Held { get; } = [];

    public bool Exists(string calendarKey, IReadOnlyCollection<DraftEntry> draft) => Known.Contains(calendarKey);

    public Result<IDisposable> Begin(IEnumerable<string> calendarKeys, IReadOnlyCollection<DraftEntry> draft)
    {
        var keys = calendarKeys.ToList();
        if (keys.Find(k => !Known.Contains(k)) is { } missing)
        {
            return Error.NotFound("scheduling.calendar.not_found", ("key", missing));
        }

        Held.AddRange(keys);
        return new Lease(this, keys);
    }

    private sealed class Lease(FakeCalendarUsage owner, List<string> keys) : IDisposable
    {
        public void Dispose() => keys.ForEach(k => owner.Held.Remove(k));
    }
}

/// <summary>Rights that allow everything but what a test takes away.</summary>
internal sealed class FakeRights : IRightsEvaluator, IRightsDelegation
{
    public HashSet<(UserId User, string Permission, DeviceId? Device)> Denied { get; } = [];

    public HashSet<DeviceId> AtNightOnly { get; } = [];

    /// <summary>The only places where a user has a permission; <see langword="null"/> in the list: the whole site.</summary>
    public Dictionary<(UserId User, string Permission), HashSet<LocationId?>> Places { get; } = [];

    public Dictionary<DeviceId, GrantConstraints> Constraints { get; } = [];

    public DelegationRefusal? Refusal { get; set; }

    public DelegationRefusal? Check(UserId actor, UserId identity) => Refusal;

    public bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now) => !Denied.Contains((user, permission.Value, null));

    public AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now, ClientKind? client = null)
    {
        if (target is not AuthorizationTarget.Device { Id: var device })
        {
            // The place of an automation, or the whole site.
            return Places.TryGetValue((user, permission.Value), out var places) && !places.Contains((target as AuthorizationTarget.WholeLocation)?.Id)
                ? new(false, GrantConstraints.None, "rights.missing")
                : new(true, GrantConstraints.None, null);
        }

        return !HasPermission(user, permission, now) || Denied.Contains((user, permission.Value, device)) ? new(false, GrantConstraints.None, "rights.missing")
            : permission.Value.StartsWith("commands.", StringComparison.Ordinal) && AtNightOnly.Contains(device) ? new(false, GrantConstraints.None, RightsErrors.OutsideScheduleCode)
            : new(true, Constraints.GetValueOrDefault(device) ?? GrantConstraints.None, null);
    }

    public IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

    public IReadOnlyList<PriorityScope> GetPriorityScopes(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

    public IReadOnlyList<GrantExplanation> Explain(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now) => throw new NotSupportedException();
}

internal sealed class FakeUsers : IUserDirectory
{
    private readonly Dictionary<UserId, User> _users = [];

#pragma warning disable CS0067 // never raised: nothing here follows user changes
    public event EventHandler<UserChangedEventArgs>? Changed;
#pragma warning restore CS0067

    public UserId Add(string name, UserKind kind)
    {
        var id = UserId.New();
        _users[id] = new User(id, name, name, null, null, "en", null, kind, true, false, AuthSource.None, null, null, null, null, new HashSet<ClientKind>(), [],
            SessionPolicy.Default, MfaPolicy.Inherit, null, false, null, null, 1);
        return id;
    }

    public void Change(UserId id, Func<User, User> change) => _users[id] = change(_users[id]);

    public Result<User> Get(UserId id) => _users.TryGetValue(id, out var u) ? u : Error.NotFound("identity.user.not_found", ("id", id));

    public Result<User> FindByLogin(string login) => throw new NotSupportedException();

    public Page<User> Query(UserQuery query, PageRequest page) => new([.. _users.Values.Where(u => query.Kind is null || u.Kind == query.Kind)], null);

    public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(UserId id, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>Devices in flat locations, two to a page.</summary>
internal sealed class FakeRegistry(ITypeCatalog catalog) : IRegistryReader
{
    private readonly Dictionary<DeviceId, Device> _devices = [];

#pragma warning disable CS0067 // never raised: nothing here follows registry changes
    public event EventHandler<RegistryChangedEventArgs>? Changed;
#pragma warning restore CS0067

    public long Revision { get; set; }

    /// <summary>Runs during the next query: something changes while somebody asks.</summary>
    public Action? During { get; set; }

    public Site Site { get; set; } = new(SiteId.New(), LocalizedName.Of("Site"), "UTC", 1);

    /// <summary>The place a place is in.</summary>
    public Dictionary<LocationId, LocationId> Parents { get; } = [];

    public DeviceId Add(string type, LocationId location)
    {
        var id = DeviceId.New();
        var definition = catalog.GetLatest(TypeId.FromTrusted(type), 1).Value;
        _devices[id] = new Device(id, definition.Ref, ServerId.New(), null, "n", null, type, location, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(),
            new HashSet<CapabilityId>(), null, true, false, false, DateTimeOffset.UnixEpoch, 1);
        Revision++;
        return id;
    }

    public void Move(DeviceId device, LocationId location)
    {
        _devices[device] = _devices[device] with { LocationId = location };
        Revision++;
    }

    public Result<Device> GetDevice(DeviceId id) => _devices.TryGetValue(id, out var d) ? d : Error.NotFound("registry.device.not_found");

    /// <summary>Devices per page: few, so that every reader has to ask for the next one.</summary>
    public int PageSize { get; set; } = 2;

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page)
    {
        var types = _devices.Values.ToDictionary(d => d.Id, d => catalog.Get(d.Type).Value);
        var found = _devices.Values.Where(d => query.Ids?.Contains(d.Id) != false && query.LocationsSubtree?.Contains(d.LocationId) != false
            && query.Types?.Any(types[d.Id].IsA) != false && query.Categories?.Contains(types[d.Id].Category) != false && query.TagsAll is null or { Count: 0 } && query.TagsAny is null)
            .OrderBy(d => d.Id.Value).ToList();
        (var during, During) = (During, null);
        during?.Invoke();
        var from = page.Cursor is { } c ? int.Parse(c, System.Globalization.CultureInfo.InvariantCulture) : 0;
        return new([.. found.Skip(from).Take(PageSize)], from + PageSize < found.Count ? (from + PageSize).ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    public Result<Location> GetLocation(LocationId id) => throw new NotSupportedException();

    public IReadOnlyList<Location> GetLocationTree() => throw new NotSupportedException();

    public IReadOnlyList<Location> GetAncestors(LocationId id) => Parents.TryGetValue(id, out var parent)
        ? [new Location(parent, null, LocalizedName.Of("place"), LocationKind.Building, "place", 0, null, null, null, 0, 1), .. GetAncestors(parent)] : [];

    public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) => throw new NotSupportedException();

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => throw new NotSupportedException();

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    /// <summary>The cameras that view a device.</summary>
    public Dictionary<DeviceId, List<DeviceId>> Cameras { get; } = [];

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => (kind, direction) == (LinkKind.CameraViews, LinkDirection.Incoming)
        ? [.. (Cameras.GetValueOrDefault(device) ?? []).Select(c => new DeviceLink(LinkId.New(), LinkKind.CameraViews, c, device, 1))]
        : throw new NotSupportedException();

    public Result<DeviceLink> GetLink(LinkId id) => throw new NotSupportedException();

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<Tag> GetTags() => [];

    public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => throw new NotSupportedException();

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();
}

/// <summary>The states of the devices; a test sets what the state module would have applied.</summary>
internal sealed class FakeStates(ITypeCatalog catalog, FakeRegistry registry) : IStateReader
{
    private readonly Dictionary<Guid, Dictionary<PropertyPath, PropertyState>> _properties = [];

    public long CurrentSequence => 0;

    public void Set(DeviceId device, string path, WpValue value) =>
        (_properties.TryGetValue(device.Value, out var known) ? known : _properties[device.Value] = [])[PropertyPath.FromTrusted(path)] =
            new PropertyState(PropertyPath.FromTrusted(path), value, Quality.Good, null, new DateTimeOffset(2026, 12, 24, 11, 0, 0, TimeSpan.Zero), null, 1, null);

    /// <summary>Devices without a state yet.</summary>
    public HashSet<Guid> Unknown { get; } = [];

    public Result<DeviceState> Get(Guid entityId)
    {
        if (Unknown.Contains(entityId))
        {
            return Error.NotFound("state.not_found");
        }

        var device = registry.GetDevice(DeviceId.From(entityId)).Value;
        catalog.Get(device.Type).IsSuccess.ShouldBeTrue();
        return new DeviceState(entityId, EntityKind.Device, device.Type, _properties.GetValueOrDefault(entityId) ?? [], new HealthState(Connectivity.Online, [], null, null, null),
            new StateSummary(OverallState.Normal, OverallState.Normal, null, new Dictionary<PropertyPath, Severity>()), false, new Dictionary<EventPath, LastEvent>(), 1, DateTimeOffset.UnixEpoch);
    }

    public IReadOnlyList<DeviceState> GetMany(IReadOnlyCollection<Guid> entityIds) => throw new NotSupportedException();

    public Result<Page<DeviceState>> Query(StateQuery query, PageRequest page) => throw new NotSupportedException();
}

internal sealed class FakeCommands : ICommandService
{
    public Dictionary<CommandId, Command> Known { get; } = [];

    public Result<Command> Get(CommandId id) => Known.TryGetValue(id, out var command) ? command : Error.NotFound("commands.command.not_found");

    /// <summary>What the command service does with a request.</summary>
    public Func<CommandRequest, Task<Result<CommandAccepted>>>? OnRequest { get; set; }

    public List<CommandRequest> Requests { get; } = [];

    public Task<Result<CommandAccepted>> RequestAsync(CommandRequest request, CancellationToken ct)
    {
        lock (Requests)
        {
            Requests.Add(request);
        }

        return OnRequest!(request);
    }

    public Task<Result> CancelAsync(CommandId id, CommandIssuer actor, CancellationToken ct, Guid? operation = null) => throw new NotSupportedException();

    public Task<Result> ApproveAsync(CommandId id, UserId approver, SessionId session, CancellationToken ct, Guid? operation = null) => throw new NotSupportedException();

    public Task<Result> RejectAsync(CommandId id, UserId approver, string reason, CancellationToken ct, Guid? operation = null) => throw new NotSupportedException();

    public Result<Page<Command>> List(CommandListQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<AvailableCommand> GetAvailable(DeviceId device, CommandIssuer who) => throw new NotSupportedException();

    public Result<CommandGroup> GetGroup(CommandId id) => throw new NotSupportedException();

    public Task<Result<CommandAccepted>> RetryFailedAsync(CommandId id, CommandIssuer issuer, string? reason, string? stepUpToken, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>The clock of the site over the real time triggers, as the host connects it; without them it only checks times.</summary>
internal sealed class Times(ITimeTriggerService? triggers) : IAutomationTimes
{
    public bool CanRead(AutomationTimes times) => times is not AutomationTimes.Cron cron || TimeTriggerService.IsCron(cron.Expression);

    public bool EverCome(AutomationTimes times) => TimeTriggerService.EverFires(SpecOf(times, null));

    public IDisposable Register(string key, AutomationTimes times, string timeZone, Func<TimeCame, CancellationToken, ValueTask> came) =>
        triggers!.Register("automations", key, SpecOf(times, timeZone), MissedPolicy.FireLast, (fired, ct) => came(new TimeCame(fired.ScheduledAt, fired.LeftOut, fired.LeftOutSince), ct));

    private static TriggerSpec SpecOf(AutomationTimes times, string? timeZone) => times switch
    {
        AutomationTimes.Cron cron => new TriggerSpec.Cron(cron.Expression, timeZone),
        AutomationTimes.Calendar calendar => new TriggerSpec.CalendarEdge(calendar.Key, Enum.Parse<EdgeKind>(calendar.Edge.ToString())),
        AutomationTimes.Sun sun => new TriggerSpec.Sun(Enum.Parse<SunEvent>(sun.Event.ToString()), sun.Offset, null, new GeoPoint(sun.Latitude, sun.Longitude, null)),
        _ => throw new NotSupportedException(),
    };
}
