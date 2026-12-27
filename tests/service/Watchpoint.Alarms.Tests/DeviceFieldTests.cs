using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Expressions;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Shared;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>The fields of <c>device</c> in rules (spec EXP §4.5, ALM §4.3): their values from the registry and the state, and when they are looked at (ALM-U-209…213).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class DeviceFieldTests
{
    private const string Position = "doorPosition.position";

    private static readonly IExpressionCompiler _compiler = new ServiceCollection().AddWatchpointExpressions().BuildServiceProvider().GetRequiredService<IExpressionCompiler>();

    private readonly World _world = new();
    private readonly Harness _h = new();

    public DeviceFieldTests()
    {
        _h.DeviceSource = new StateDeviceSource(_world, _world, _world);
        _h.UseEvaluator(_h.NewEvaluator());
    }

    [Theory]
    [InlineData("\"vip\" in device.tags")]
    [InlineData("!(\"public\" in device.tags) && size(device.tags) == 1")]
    [InlineData("\"00000000-0000-0000-0000-000000000002\" in device.location")]
    [InlineData("device.location[0] == \"00000000-0000-0000-0000-000000000001\" && device.location[2] == \"00000000-0000-0000-0000-000000000003\"")]
    [InlineData("device.type == \"ac.door\"")]
    [InlineData("device.isA(\"ac.door\") && device.isA(\"ac.accessPoint\") && !device.isA(\"ac.zone\")")]
    [InlineData("device.name == \"Main entrance\"")]
    [InlineData("device.attributes.wing == \"north\"")]
    [InlineData("has(device.attributes.wing) && !has(device.attributes.floor)")]
    [InlineData("device.enabled && !device.maintenance")]
    [InlineData("device.quality(\"doorPosition.position\") == \"uncertain\"")]
    [InlineData("device.changedAgo(\"doorPosition.position\") == duration(\"PT10M\")")]
    [InlineData("device.doorPosition.position == \"open\"")]
    public void ALM_U_209_Every_field_of_the_device_has_its_value(string expression)
    {
        _world.Position("open", Quality.Uncertain, Ids.T0.AddMinutes(-10));
        Holds(expression).ShouldBeTrue();
    }

    [Fact]
    public void ALM_U_210_What_the_registry_knows_needs_no_state()
    {
        Holds("\"vip\" in device.tags && device.isA(\"ac.accessPoint\") && device.name == \"Main entrance\"").ShouldBeTrue();
        Holds("has(device.doorPosition.position)").ShouldBeFalse();
        Value("device.quality(\"doorPosition.position\")").ShouldBe(WpValue.Null);
        Value("device.changedAgo(\"doorPosition.position\")").ShouldBe(WpValue.Null);
        Value("device.overall").ShouldBe(WpValue.Null);

        // The name an integration gave, as long as nobody gave another; a server that is gone makes every value stale; a value from the future is not negative.
        _world.Device = _world.Device with { DisplayName = null };
        Holds("device.name == \"DOOR-1\"").ShouldBeTrue();
        _world.Position("open", Quality.Good, Ids.T0.AddSeconds(5), serverUnavailable: true);
        Holds("device.quality(\"doorPosition.position\") == \"stale\" && device.changedAgo(\"doorPosition.position\") == duration(\"PT0S\")").ShouldBeTrue();
        new StateDeviceSource(_world, _world, _world).Find(Ids.D2, Ids.T0).ShouldBeNull("neither the registry nor the state knows it");
    }

    [Fact]
    public void ALM_U_273_The_shared_device_vectors_hold_in_rules_with_and_without_a_state()
    {
        var file = DeviceVectors.Read("capabilities.json");
        foreach (var (id, type, state, source, result) in file.Vectors)
        {
            _world.Type = type;
            _world.State = state;
            Evaluate(source, file.Types).AsCondition().ShouldBe(result, id);
        }

        // What a type has needs no state.
        _world.Type = file.Types[0];
        _world.State = null;
        Evaluate("has(device.lockable) && !has(device.lockable.lockState)", file.Types).AsCondition().ShouldBeTrue();
    }

    [Fact]
    public void ALM_U_274_A_rule_on_a_capability_alone_is_looked_at_when_the_registry_changes()
    {
        var door = _world.Type;
        _world.Type = door with { Capabilities = new Dictionary<CapabilityId, CapabilityUseDefinition>() };
        Load(new RuleTrigger.OnState("has(device.doorPosition)"));
        _h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D1, Connectivity.Online, [], Ids.T0)).ShouldBeEmpty();

        // The next version of the type has it: nothing happens to the door.
        _world.Type = door;
        _h.Facts.Revision++;
        Raises(_h.Evaluator.Process(Harness.Tick(1))).ShouldHaveSingleItem();
    }

    [Fact]
    public void ALM_U_211_An_event_rule_with_a_device_field_raises_also_for_a_device_without_state()
    {
        Load(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Manual()), "\"vip\" in device.tags && device.isA(\"ac.door\")");
        Raises(_h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1))).ShouldHaveSingleItem();
    }

    [Fact]
    public void ALM_U_212_A_state_rule_follows_fields_that_change_without_a_record()
    {
        // Open for ten minutes: nothing happens to the door in between.
        Load(new RuleTrigger.OnState("device.doorPosition.position == \"open\" && device.changedAgo(\"doorPosition.position\") >= duration(\"PT10M\")"), key: "r.ago");
        var tag = Load(new RuleTrigger.OnState("\"public\" in device.tags"), key: "r.tag");
        var stale = Load(new RuleTrigger.OnState("device.quality(\"doorPosition.position\") == \"stale\""), key: "r.stale");
        _world.Position("open", Quality.Good, Ids.T0);
        _h.Evaluator.Process(Harness.State(Ids.D1)).ShouldBeEmpty();
        _h.Evaluator.Process(Harness.Tick(599)).ShouldBeEmpty();
        Raises(_h.Evaluator.Process(Harness.Tick(600))).ShouldHaveSingleItem();

        Tag(Ids.Public);
        Raises(_h.Evaluator.Process(Harness.Tick(601))).ShouldHaveSingleItem().Rule.ShouldBe(tag);
        Tag(Ids.Vip);
        Resolves(_h.Evaluator.Process(Harness.Tick(602))).ShouldHaveSingleItem().Rule.ShouldBe(tag);

        _world.Position("open", Quality.Stale, Ids.T0);
        Raises(_h.Evaluator.Process(Harness.Tick(603))).ShouldHaveSingleItem().Rule.ShouldBe(stale);

        // A door known by its health only is looked at too.
        _h.UseEvaluator(_h.NewEvaluator());
        Tag(Ids.Public);
        Raises(_h.Evaluator.Process(new AlarmInput.HealthInput(Ids.D1, Connectivity.Online, [], Ids.T0))).ShouldContain(r => r.Rule == tag);
    }

    [Fact]
    public void ALM_U_213_An_end_condition_on_such_a_field_ends_the_alarm_without_a_record()
    {
        Load(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnCondition("device.changedAgo(\"doorPosition.position\") >= duration(\"PT5M\")")));
        _world.Position("closed", Quality.Good, Ids.T0);
        Raises(_h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D1))).ShouldHaveSingleItem();
        _h.Evaluator.Process(Harness.Tick(299)).ShouldBeEmpty();
        Resolves(_h.Evaluator.Process(Harness.Tick(300))).ShouldHaveSingleItem();
        _h.Evaluator.Process(Harness.Tick(301)).ShouldBeEmpty();
    }

    private static List<AlarmRequest.Raise> Raises(IEnumerable<AlarmRequest> requests) => [.. requests.OfType<AlarmRequest.Raise>()];

    private static List<AlarmRequest.Resolve> Resolves(IEnumerable<AlarmRequest> requests) => [.. requests.OfType<AlarmRequest.Resolve>()];

    /// <summary>The registry changes: the door has this tag instead.</summary>
    private void Tag(TagId tag)
    {
        _world.Device = _world.Device with { Tags = [tag] };
        _h.Facts.Revision++;
    }

    private AlarmRuleId Load(RuleTrigger trigger, string? condition = null, string key = "r.field") =>
        _h.Load(Harness.Rule(trigger, key, new RuleScope(Devices: [Ids.D1]), condition)).Rule.Id;

    private bool Holds(string expression) => Evaluate(expression).AsCondition();

    private WpValue Value(string expression) => Evaluate(expression).Value;

    private EvalResult Evaluate(string expression, IReadOnlyList<DeviceTypeDefinition>? types = null)
    {
        var compiled = _compiler.Compile(expression, new ExpressionEnvironment { DeviceTypes = types ?? [Types.DoorType()] }, ExpectedType.Any);
        compiled.Success.ShouldBeTrue(string.Join("; ", compiled.Diagnostics.Select(d => d.Code)));
        var source = _h.DeviceSource!;
        var result = compiled.Expression!.Evaluate(new EvaluationContext(Ids.T0, SiteTimeZone.FromIana("UTC").Value, Ids.D1, source.Find(Ids.D1, Ids.T0), null, _h.Calendars, source));
        result.ErrorCode.ShouldBeNull();
        return result;
    }

    /// <summary>One door (<see cref="Ids.D1"/>) in the registry, with a state once it has one.</summary>
    private sealed class World : IRegistryReader, IStateReader, ITypeCatalog
    {
        private DeviceState? _state;

#pragma warning disable CS0067 // never raised: the engine asks
        public event EventHandler<RegistryChangedEventArgs>? Changed;

        event EventHandler<CatalogChangedEventArgs>? ITypeCatalog.Changed
        {
            add { }
            remove { }
        }
#pragma warning restore CS0067

        public Device Device { get; set; } = new(Ids.D1, Types.DoorType().Ref, Ids.Server, null, "1", LocalizedName.Of("Main entrance"), "DOOR-1", Ids.Room, [Ids.Vip],
            new Dictionary<string, WpValue> { ["wing"] = WpValue.String("north") }, new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false,
            DateTimeOffset.UnixEpoch, 1);

        public DeviceTypeDefinition Type { get; set => (field, Device) = (value, Device with { Type = value.Ref }); } = Types.DoorType();

        public DeviceState? State { set => _state = value is null ? null : value with { EntityId = Ids.D1.Value }; }

        public long Revision => 1;

        public Site Site => throw new NotSupportedException();

        public long CurrentSequence => 1;

        public void Position(string value, Quality quality, DateTimeOffset changed, bool serverUnavailable = false)
        {
            var path = PropertyPath.Parse(DeviceFieldTests.Position).Value;
            _state = new DeviceState(Ids.D1.Value, EntityKind.Device, Device.Type,
                new Dictionary<PropertyPath, PropertyState> { [path] = new(path, WpValue.Enum(value), quality, changed, changed, changed, 1, null) }, HealthState.Unknown,
                new StateSummary(OverallState.Normal, OverallState.Normal, null, new Dictionary<PropertyPath, Severity>()), serverUnavailable, new Dictionary<EventPath, LastEvent>(), 1, changed);
        }

        public Result<DeviceState> Get(Guid entityId) => _state is { } s && entityId == Ids.D1.Value ? s : Error.NotFound("state.not_found");

        public Result<DeviceTypeDefinition> Get(TypeRef type) => Type;

        public Result<Device> GetDevice(DeviceId id) => id == Device.Id ? Device : Error.NotFound("registry.device.not_found");

        public IReadOnlyList<Location> GetAncestors(LocationId id) => [Place(Ids.Root), Place(Ids.Floor)];

        public DeviceEnrichment GetEnrichment(DeviceId id) => new(id, Device.DisplayName?.Default ?? Device.VendorName, Device.ServerId, Device.LocationId, "", [],
            [.. Device.Tags.Select(t => t == Ids.Vip ? "vip" : "public")], Device.Type, [], Device.Enabled, Device.Maintenance);

        public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => [];

        public Result<DeviceLink> GetLink(LinkId id) => RegistryErrors.LinkNotFound(id.Value.ToString());

        public IReadOnlyList<DeviceState> GetMany(IReadOnlyCollection<Guid> entityIds) => throw new NotSupportedException();

        public Result<Page<DeviceState>> Query(StateQuery query, PageRequest page) => throw new NotSupportedException();

        public Result<Location> GetLocation(LocationId id) => throw new NotSupportedException();

        public IReadOnlyList<Location> GetLocationTree() => throw new NotSupportedException();

        public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

        public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) => throw new NotSupportedException();

        public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => throw new NotSupportedException();

        public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

        public Page<Device> QueryDevices(DeviceQuery query, PageRequest page) => throw new NotSupportedException();

        public Page<Server> QueryServers(ServerQuery query, PageRequest page) => throw new NotSupportedException();

        public IReadOnlyList<Tag> GetTags() => throw new NotSupportedException();

        public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

        public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => throw new NotSupportedException();

        public Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) => throw new NotSupportedException();

        public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => throw new NotSupportedException();

        public Result<CapabilityDefinition> GetCapability(CapabilityId id, SemVersion version) => throw new NotSupportedException();

        public Task<Result<CatalogChange>> RegisterPackageAsync(PackageId package, SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result> UnregisterPackageAsync(PackageId package, SemVersion packageVersion, CancellationToken ct) => throw new NotSupportedException();

        private static Location Place(LocationId id) => new(id, null, LocalizedName.Of("Place"), LocationKind.Zone, "", 0, null, null, null, 0, 1);
    }
}
