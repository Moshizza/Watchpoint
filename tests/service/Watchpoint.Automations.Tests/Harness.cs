using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Expressions;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scheduling.Contracts;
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
        _library = services.BuildServiceProvider();
        var catalog = _library.GetRequiredService<ITypeCatalog>();
        Registry = new FakeRegistry(catalog);
        DoorA1 = Registry.Add("ac.door", BuildingA);
        DoorA2 = Registry.Add("ac.door", BuildingA);
        DoorB = Registry.Add("ac.door", BuildingB);
        ZoneB = Registry.Add("intrusion.zone", BuildingB);
        Robot = Users.Add("Fire robot", UserKind.Script);
        var site = new SiteTypes(Registry, catalog);
        Compiler = new FlowCompiler(_library.GetRequiredService<IExpressionCompiler>(), site, _library.GetRequiredService<IValueValidator>());
        Identities = new IdentityCheck(site, Users, Rights, Rights, Time);
        Documents = new AutomationDocuments(Store, Compiler, Identities, Calendars);
        Uses = new AutomationCalendars(Store, Compiler);
        Applier = new AutomationApplier(Store, Uses, Calendars);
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

    public AutomationDocuments Documents { get; }

    public AutomationCalendars Uses { get; }

    public AutomationApplier Applier { get; }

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
        [.. (await Documents.ValidateAsync(Entry(document), new View(actor ?? Alice), Ct)).Where(p => p.Code != Contracts.AutomationErrors.EngineNotAvailable)];

    public async Task<bool> StepUpAsync(JsonObject document) => await Documents.RequiresStepUpAsync(Entry(document), new View(Alice), Ct);

    public void Dispose() => _library.Dispose();

    internal sealed class View(UserId? actor, params DraftEntry[] entries) : IDraftView
    {
        public UserId? Actor => actor;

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
            (value is null or string or int or long or double or decimal or bool or List<string>).ShouldBeTrue($"{problem.Code} {name}: {value?.GetType()}");
        }

        return problem;
    }
}

internal sealed class FakeStore : IAutomationStore
{
    public Dictionary<Guid, AutomationRecord> Rows { get; } = [];

    public Task<IReadOnlyList<AutomationRecord>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AutomationRecord>>([.. Rows.Values]);

    public Task<AutomationRecord?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(id));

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
            Rows.Add(row.Id, row);
        }

        return Task.CompletedTask;
    }
}

internal sealed class FakeCalendarUsage : ICalendarUsage
{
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

    public Dictionary<DeviceId, GrantConstraints> Constraints { get; } = [];

    public DelegationRefusal? Refusal { get; set; }

    public DelegationRefusal? Check(UserId actor, UserId identity) => Refusal;

    public bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now) => !Denied.Contains((user, permission.Value, null));

    public AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now, ClientKind? client = null)
    {
        var device = ((AuthorizationTarget.Device)target).Id;
        return !HasPermission(user, permission, now) || Denied.Contains((user, permission.Value, device)) ? new(false, GrantConstraints.None, "rights.missing")
            : permission.Value.StartsWith("commands.", StringComparison.Ordinal) && AtNightOnly.Contains(device) ? new(false, GrantConstraints.None, RightsErrors.OutsideScheduleCode)
            : new(true, Constraints.GetValueOrDefault(device) ?? GrantConstraints.None, null);
    }

    public IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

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

    public Page<User> Query(UserQuery query, PageRequest page) => throw new NotSupportedException();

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

    public long Revision => _devices.Count;

    public Site Site => throw new NotSupportedException();

    public DeviceId Add(string type, LocationId location)
    {
        var id = DeviceId.New();
        var definition = catalog.GetLatest(TypeId.FromTrusted(type), 1).Value;
        _devices[id] = new Device(id, definition.Ref, ServerId.New(), null, "n", null, type, location, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(),
            new HashSet<CapabilityId>(), null, true, false, false, DateTimeOffset.UnixEpoch, 1);
        return id;
    }

    public Result<Device> GetDevice(DeviceId id) => _devices.TryGetValue(id, out var d) ? d : Error.NotFound("registry.device.not_found");

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page)
    {
        var types = _devices.Values.ToDictionary(d => d.Id, d => catalog.Get(d.Type).Value);
        var found = _devices.Values.Where(d => query.Ids?.Contains(d.Id) != false && query.LocationsSubtree?.Contains(d.LocationId) != false
            && query.Types?.Any(types[d.Id].IsA) != false && query.Categories?.Contains(types[d.Id].Category) != false && query.TagsAll is null or { Count: 0 } && query.TagsAny is null)
            .OrderBy(d => d.Id.Value).ToList();
        var from = page.Cursor is { } c ? int.Parse(c, System.Globalization.CultureInfo.InvariantCulture) : 0;
        return new([.. found.Skip(from).Take(2)], from + 2 < found.Count ? (from + 2).ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    public Result<Location> GetLocation(LocationId id) => throw new NotSupportedException();

    public IReadOnlyList<Location> GetLocationTree() => throw new NotSupportedException();

    public IReadOnlyList<Location> GetAncestors(LocationId id) => throw new NotSupportedException();

    public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) => throw new NotSupportedException();

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => throw new NotSupportedException();

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => throw new NotSupportedException();

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<Tag> GetTags() => throw new NotSupportedException();

    public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => throw new NotSupportedException();

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();
}
