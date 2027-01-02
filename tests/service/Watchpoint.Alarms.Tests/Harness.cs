using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Expressions;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Alarms.Tests;

/// <summary>Fakes and builders shared by the tests: a door type, a registry of a few doors, the real expression compiler.</summary>
internal static class Ids
{
    public static readonly TypeId Door = TypeId.FromTrusted("ac.door");
    public static readonly TypeId AccessPoint = TypeId.FromTrusted("ac.accessPoint");
    public static readonly TypeId Zone = TypeId.FromTrusted("ac.zone");
    public static readonly DeviceId D1 = DeviceId.From(Guid.Parse("00000000-0000-0000-0000-0000000000d1"));
    public static readonly DeviceId D2 = DeviceId.From(Guid.Parse("00000000-0000-0000-0000-0000000000d2"));
    public static readonly DeviceId D3 = DeviceId.From(Guid.Parse("00000000-0000-0000-0000-0000000000d3"));
    public static readonly LocationId Root = LocationId.From(Guid.Parse("00000000-0000-0000-0000-000000000001"));
    public static readonly LocationId Floor = LocationId.From(Guid.Parse("00000000-0000-0000-0000-000000000002"));
    public static readonly LocationId Room = LocationId.From(Guid.Parse("00000000-0000-0000-0000-000000000003"));
    public static readonly ServerId Server = ServerId.From(Guid.Parse("00000000-0000-0000-0000-0000000000a1"));
    public static readonly TagId Vip = TagId.From(Guid.Parse("00000000-0000-0000-0000-0000000000b1"));
    public static readonly TagId Public = TagId.From(Guid.Parse("00000000-0000-0000-0000-0000000000b2"));
    public static readonly DateTimeOffset T0 = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
}

internal sealed class FakeFacts : IDeviceFactsSource
{
    public Dictionary<DeviceId, DeviceFacts> Devices { get; } = [];

    public long Revision { get; set; }

    public DeviceFacts? Find(DeviceId id) => Devices.GetValueOrDefault(id);

    public IEnumerable<DeviceFacts> All() => Devices.Values;

    public void Add(DeviceId id, LocationId location, IEnumerable<LocationId>? above = null, IEnumerable<TagId>? tags = null, bool enabled = true,
        TypeId? type = null, Category category = Category.AccessControl, ServerId? server = null) =>
        Devices[id] = new DeviceFacts(id, [type ?? Ids.Door, Ids.AccessPoint], category, [location, .. above ?? []], server ?? Ids.Server,
            new HashSet<TagId>(tags ?? []), enabled);
}

internal sealed class ExprObject : IExprObject
{
    private readonly Dictionary<string, WpValue> _members = new(StringComparer.Ordinal);

    public ExprObject Set(string name, WpValue value)
    {
        _members[name] = value;
        return this;
    }

    public bool TryGetMember(string name, out WpValue value) => _members.TryGetValue(name, out value);

    public bool HasMember(string name) => _members.TryGetValue(name, out var v) && v.Kind != WpValueKind.Null;

    public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result)
    {
        result = WpValue.Null;
        return false;
    }
}

internal sealed class FakeDevices : IAlarmDeviceSource
{
    public Dictionary<DeviceId, ExprObject> States { get; } = [];

    public Dictionary<(DeviceId, string, string), IReadOnlyList<WpValue>> Linked { get; } = [];

    public IExprObject? Find(DeviceId id, DateTimeOffset at) => States.GetValueOrDefault(id);

    public IAlarmDeviceSource SeenBy(Api.Contracts.IVisibleScope visible, Api.Contracts.IVisibleScope personalDataOf) => this;

    public IReadOnlyList<WpValue> LinkedState(DeviceId device, string linkKind, string propertyPath) =>
        Linked.GetValueOrDefault((device, linkKind, propertyPath)) ?? [];

    public void Position(DeviceId id, string position) => States[id] = new ExprObject().Set("doorPosition.position", WpValue.String(position));

    public HashSet<DeviceId> ServerDown { get; } = [];

    public bool IsServerUnavailable(DeviceId device) => ServerDown.Contains(device);

    public Dictionary<DeviceId, DeviceCondition> Conditions { get; } = [];

    public DeviceCondition? Now(DeviceId device) => Conditions.GetValueOrDefault(device);
}

internal sealed class FakeCalendars : ICalendarProbe
{
    public HashSet<string> Active { get; } = [];

    public event EventHandler? Changed;

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public bool IsActive(string calendar, DateTimeOffset at) => Active.Contains(calendar);

    public bool Exists(string calendar) => Active.Contains(calendar);
}

internal sealed class FakeEnvironment : IRuleEnvironment
{
    private static readonly ParameterSchema _payload = new(JsonDocument.Parse("{}").RootElement);

    public HashSet<string> Kinds { get; } = ["doorPosition.forced", "doorPosition.closedAgain", "accessEvents.denied", "accessEvents.granted", "zoneInput.activated", "doorPosition.opened"];

    public HashSet<string> SystemKinds { get; } = ["sysevent:identity.accountLocked", "sysevent:identity.breakGlassUsed"];

    public HashSet<string> CalendarKeys { get; } = ["office-hours", "night"];

    public HashSet<ProcedureId> Procedures { get; } = [];

    public IReadOnlySet<string> Calendars => CalendarKeys;

    public IReadOnlyList<DeviceTypeDefinition> TypesInScope(RuleScope scope) => [Types.DoorType()];

    public bool TryGetEvent(string kind, IReadOnlyList<DeviceTypeDefinition> types, out EventDefinition? definition)
    {
        definition = null;
        if (SystemKinds.Contains(kind))
        {
            return true;
        }

        if (!Kinds.Contains(kind))
        {
            return false;
        }

        definition = new EventDefinition(EventPath.FromTrusted(kind), Severity.Warning, _payload, []);
        return true;
    }

    public bool ProcedureExists(ProcedureId id) => Procedures.Contains(id);
}

internal static class Types
{
    private static readonly ParameterSchema _attributes =
        new(JsonDocument.Parse("""{"type":"object","properties":{"wing":{"type":"string"},"floor":{"type":"string"}}}""").RootElement);


    public static DeviceTypeDefinition DoorType()
    {
        var capId = CapabilityId.FromTrusted("doorPosition");
        var path = new PropertyPath(capId, MemberId.FromTrusted("position"));
        var tamper = new PropertyPath(CapabilityId.FromTrusted("tamper"), MemberId.FromTrusted("tampered"));
        var position = new PropertyDefinition(path, "enum",
            [new EnumValueDefinition("closed", Severity.Normal), new EnumValueDefinition("open", Severity.Warning), new EnumValueDefinition("heldOpen", Severity.Warning),
                new EnumValueDefinition("forced", Severity.Alarm)],
            null, null, null, null, null, null, false, new HistoryPolicy("all"), null, null, null);
        var tampered = new PropertyDefinition(tamper, "boolean", [], null, null, null, null, null, null, false, new HistoryPolicy("all"), null, null, null);
        return new DeviceTypeDefinition
        {
            Ref = new TypeRef(Ids.Door, new SemVersion(1, 0, 0)),
            Role = TypeRole.Device,
            Category = Category.AccessControl,
            Source = "standard",
            Lineage = [new TypeRef(Ids.Door, new SemVersion(1, 0, 0)), new TypeRef(Ids.AccessPoint, new SemVersion(1, 0, 0))],
            Capabilities = new Dictionary<CapabilityId, CapabilityUseDefinition> { [capId] = new CapabilityUseDefinition(capId, new SemVersion(1, 0, 0), false) },
            Properties = new Dictionary<PropertyPath, PropertyDefinition> { [path] = position, [tamper] = tampered },
            Commands = new Dictionary<CommandPath, CommandDefinition>(),
            Events = new Dictionary<EventPath, EventDefinition>(),
            Attributes = _attributes,
            AllowedChildTypes = [],
            LicenceClass = LicenceClass.Full,
            Display = new TypeDisplay("door", "door", "doorPosition.position"),
            StateOverrides = [],
            DefaultAlarmRules = [],
            DefaultLinks = [],
        };
    }
}

/// <summary>A rule engine over the fakes, with the real expression compiler.</summary>
internal sealed class Harness
{
    private static readonly IExpressionCompiler _compiler = new ServiceCollection().AddWatchpointExpressions().BuildServiceProvider().GetRequiredService<IExpressionCompiler>();
    private RuleIndex _index = RuleIndex.Empty;

    public Harness()
    {
        Facts.Add(Ids.D1, Ids.Room, [Ids.Floor, Ids.Root], [Ids.Public]);
        Facts.Add(Ids.D2, Ids.Floor, [Ids.Root], [Ids.Vip]);
        Facts.Add(Ids.D3, Ids.Root);
        Compiler = new RuleCompiler(_compiler, Environment);
        Overrides = new OverrideResolver(Facts);
        Scope = new ScopeResolver(Facts);
        Evaluator = NewEvaluator();
        foreach (var d in new[] { Ids.D1, Ids.D2, Ids.D3 })
        {
            Devices.Position(d, "closed");
        }
    }

    public IReadOnlyList<CompiledRule> IndexRules => _index.Rules;

    public FakeFacts Facts { get; } = new();

    public FakeEnvironment Environment { get; } = new();

    public FakeDevices Devices { get; } = new();

    /// <summary>Gets or sets a device source instead of <see cref="Devices"/>; set it before <see cref="UseEvaluator"/>.</summary>
    public IAlarmDeviceSource? DeviceSource { get; set; }

    public FakeCalendars Calendars { get; } = new();

    public SiteTimeZone Zone { get; set; } = SiteTimeZone.FromIana("UTC").Value;

    public RuleCompiler Compiler { get; }

    public OverrideResolver Overrides { get; }

    public ScopeResolver Scope { get; }

    public RuleEvaluator Evaluator { get; private set; }

    public List<(AlarmRuleId Rule, string Code)> Errors { get; } = [];

    public List<(AlarmRuleId Rule, int Count)> Evictions { get; } = [];

    public RuleEvaluator NewEvaluator() => NewEvaluator(5000);

    public RuleEvaluator NewEvaluator(int tickBudget, int maxKeysPerRule = RuleEvaluator.DefaultMaxKeysPerRule) =>
        new(() => _index, Scope, Overrides, Facts, DeviceSource ?? Devices, Calendars, () => Zone, tickBudget, (r, c) => Errors.Add((r, c)),
            (r, n) => Evictions.Add((r, n)), maxKeysPerRule);

    public void UseEvaluator(RuleEvaluator evaluator) => Evaluator = evaluator;

    /// <summary>Replaces the whole rule set (edits, disables and deletions).</summary>
    public void Reload(params AlarmRule[] rules) => _index = RuleIndex.Build([.. rules.Select(r => Compiler.Compile(r).Compiled!)]);

    public CompiledRule Load(AlarmRule rule)
    {
        var result = Compiler.Compile(rule);
        if (result.Compiled is null)
        {
            throw new InvalidOperationException(string.Join("; ", result.Problems.Select(p => p.Code + " " + p.Path)));
        }

        _index = RuleIndex.Build([.. _index.Rules, result.Compiled]);
        return result.Compiled;
    }

    // Before the events of every test: a rule ignores replayed events older than itself.
    private static readonly DateTimeOffset _created = new(2025, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public static AlarmRule Rule(RuleTrigger trigger, string key = "test.rule", RuleScope? scope = null, string? condition = null, TimeSpan? start = null, TimeSpan? end = null,
        int priority = 400) => new()
        {
            Id = AlarmRuleId.From(Guid.CreateVersion7(_created)),
            Key = key,
            Name = LocalizedName.Of(key),
            Scope = scope ?? new RuleScope(Types: [Ids.Door]),
            Trigger = trigger,
            Condition = condition,
            Priority = priority,
            StartDelay = start ?? TimeSpan.Zero,
            EndDelay = end ?? TimeSpan.Zero,
            Lifecycle = new LifecyclePolicy(),
        };

    public static AlarmInput.EventInput Event(string kind, DeviceId? device, int seconds = 0, ExprObject? payload = null, bool replayed = false) =>
        new(kind, device, payload, Ids.T0.AddSeconds(seconds), Replayed: replayed);

    public static AlarmInput.StateInput State(DeviceId device, int seconds = 0) =>
        new(device, [new PropertyPath(CapabilityId.FromTrusted("doorPosition"), MemberId.FromTrusted("position"))], Ids.T0.AddSeconds(seconds));

    public static AlarmInput.TickInput Tick(int seconds) => new(Ids.T0.AddSeconds(seconds));
}
