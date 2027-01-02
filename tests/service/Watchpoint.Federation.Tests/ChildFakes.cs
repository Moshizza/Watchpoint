using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Federation.Internal;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Protocol;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Storage.Contracts;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Federation.Tests;

/// <summary>The data of a child site, without its modules.</summary>
internal sealed class ChildData : IEventProjector, IAlarmQuery, IAlarmHistoryReader, IAlarmVisibility, ISystemEventCatalogue, ITypeCatalog, ILogRecordTypeRegistry
{
    public Dictionary<Guid, JournalEvent> Journal { get; } = [];

    public List<Alarm> Alarms { get; private set; } = [];

    /// <summary>Another list each time: a feed may be reading the one before.</summary>
    public void Open(params IEnumerable<Alarm> alarms) => Alarms = [.. Alarms, .. alarms];

    public void Close(Alarm alarm) => Alarms = [.. Alarms.Where(a => a != alarm)];

    public FakeRights Rights { get; } = new();

    public Accounts Users { get; } = new();

    public Dictionary<string, LocalizedName> Rules { get; } = [];

    public IReadOnlyList<(string Name, int From)> Bands => [];

    public List<SystemEventDefinition> Definitions { get; } = [];

    public IReadOnlyList<SystemEventDefinition> All => Definitions;

    public long Revision => 1;

    public event EventHandler<CatalogChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public SiteData Of(LocalSite site) => new(this, this, this, this, this, this, new PersonalData(this), this, Users, Rights, site);

    /// <summary>Called while a batch is being made.</summary>
    public Action<LogRecord> OnProject { get; set; } = _ => { };

    public JournalEvent? Project(LogRecord record)
    {
        OnProject(record);
        return Journal.GetValueOrDefault(record.Envelope.Id);
    }

    public IReadOnlyList<Alarm> GetActive(AlarmFilter filter, Api.Contracts.IVisibleScope scope) => Alarms;

    public Result<Alarm> Get(AlarmId id) => Alarms.Find(a => a.Id == id) is { } alarm ? alarm : Error.NotFound("alarms.alarm.not_found", ("id", id.Value));

    public AlarmCounters GetCounters(AlarmFilter filter, Api.Contracts.IVisibleScope scope) => throw new NotSupportedException();

    public LocalizedName? RuleName(string ruleKey) => Rules.GetValueOrDefault(ruleKey);

    public Task<Result<Page<AlarmHistoryRow>>> QueryAsync(ICurrentUser reader, AlarmHistoryQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<HistoryAlarmStatsRow>>> StatsAsync(ICurrentUser reader, AlarmStatsQuery query, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Rules whose alarms are for a group that the identity is not in.</summary>
    public HashSet<Guid> ForOthers { get; } = [];

    public IAlarmView ViewOf(UserId reader) => new View(this, Rights.GetPriorityScopes(reader, PermissionCode.FromTrusted("alarms.view"), default));

    public void Register(SystemEventDefinition definition) => Definitions.Add(definition);

    public SystemEventDefinition? Find(string kind) => Definitions.Find(d => d.Kind == kind);

    public Dictionary<TypeRef, DeviceTypeDefinition> Types { get; } = [];

    public Result<DeviceTypeDefinition> Get(TypeRef type) => Types.TryGetValue(type, out var known) ? known : Error.NotFound("model.type.not_found");

    public Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) => throw new NotSupportedException();

    public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => [.. Types.Values];

    public Result<CapabilityDefinition> GetCapability(CapabilityId id, SemVersion version) => throw new NotSupportedException();

    public Task<Result<CatalogChange>> RegisterPackageAsync(PackageId package, SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UnregisterPackageAsync(PackageId package, SemVersion packageVersion, CancellationToken ct) => throw new NotSupportedException();

    public void Register<TBody>(string kind, int schemaVersion, JsonTypeInfo<TBody> typeInfo) => throw new NotSupportedException();

    public bool TryGetSchemaVersion(string kind, out int schemaVersion) => throw new NotSupportedException();

    public bool CanRead(LogRecord record) => true;

    public JsonElement SerializeBody<TBody>(string kind, TBody body) => JsonSerializer.SerializeToElement(body, Documents.Json);

    public TBody DeserializeBody<TBody>(string kind, JsonElement body) => body.Deserialize<TBody>(Documents.Json)!;

    private sealed class View(ChildData data, IReadOnlyList<PriorityScope> scopes) : IAlarmView
    {
        private readonly IReadOnlyList<PriorityScope> _scopes = scopes;

        public bool Sees(AlarmId alarm, AlarmRuleId rule, DeviceId? device, int priority) => !data.ForOthers.Contains(rule.Value)
            && _scopes.Any(s => (device is { } d ? s.Devices?.Contains(d) != false : s.WithoutDevice) && (s.Priorities is not { } range || (priority >= range.Min && priority <= range.Max)));

        public bool IsSame(IAlarmView other) => _scopes.SequenceEqual(((View)other)._scopes);
    }
}

/// <summary>The rights of the identity of a link: for each permission everything, or some devices.</summary>
internal sealed class FakeRights : IRightsEvaluator
{
    public Dictionary<string, HashSet<DeviceId>?> Scopes { get; } = [];

    public PriorityRange? Priorities { get; set; }

    public void Everything(params string[] permissions) => Array.ForEach(permissions, p => Scopes[p] = null);

    public void Only(DeviceId device, params string[] permissions) => Array.ForEach(permissions, p => Scopes[p] = [device]);

    public bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now) => Scopes.ContainsKey(permission.Value);

    public Rights.Contracts.IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now) =>
        new Scope(Scopes.TryGetValue(permission.Value, out var devices) ? devices : []);

    public IReadOnlyList<PriorityScope> GetPriorityScopes(UserId user, PermissionCode permission, DateTimeOffset now) =>
        Scopes.TryGetValue(permission.Value, out var devices) ? [new PriorityScope(devices, devices is null, Priorities)] : [];

    public AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now, Identity.Contracts.ClientKind? client = null) =>
        throw new NotSupportedException();

    public IReadOnlyList<GrantExplanation> Explain(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now) => throw new NotSupportedException();

    private sealed class Scope(HashSet<DeviceId>? devices) : Rights.Contracts.IVisibleScope
    {
        public bool Everything => devices is null;

        public IReadOnlySet<DeviceId>? Devices => devices;

        public IReadOnlySet<LocationId>? Locations => devices is null ? null : new HashSet<LocationId>();

        public DateTimeOffset ValidUntil => DateTimeOffset.MaxValue;

        public bool ContainsDevice(DeviceId id) => devices?.Contains(id) != false;

        public bool ContainsLocation(LocationId id) => devices is null;
    }
}

internal static class Items
{
    /// <summary>What the other site reads in an item.</summary>
    public static T Read<T>(this Item? item) => Documents.Read<T>(item.ShouldNotBeNull().Document.Span)!;
}
