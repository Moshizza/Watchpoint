using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Protocol;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Time;
using EventCategory = Watchpoint.History.Contracts.EventCategory;
using TestIds = Watchpoint.Testing.Ids.TestIds;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Federation.Tests;

/// <summary>What leaves a child site (spec FED §6, §7).</summary>
public sealed class OutgoingTests
{
    private const string Alarms = "alarms.view";
    private const string Devices = "operate.devices.view";
    private const string Events = "operate.events.view";
    private const string SystemEvents = "admin.systemEvents.view";
    private const string Personal = "operate.personalData.view";

    private static readonly DeviceId _door = TestIds.Device(1);
    private static readonly DeviceId _other = TestIds.Device(2);
    private static readonly DateTimeOffset _now = TestClock.DefaultStart;
    private static readonly TypeRef _type = new(TypeId.FromTrusted("ac.door"), new SemVersion(1, 0, 0));
    private static readonly FederationFilter _all = new() { Alarms = new(), Events = new(), States = new() { Properties = ["doorPosition.*", "accessEvents.lastHolder"] }, Health = true };

    private static readonly ParameterSchema _noSchema = new(System.Text.Json.JsonSerializer.SerializeToElement(new { }));

    private readonly ChildData _data = new();
    private readonly LocalSite _site = new(() => (SiteId.New(), "plant"), () => false, "plant-1", "1.2.3");

    [Fact]
    public void FED_U_017_Only_what_the_identity_of_the_link_may_see_leaves_the_site()
    {
        // No right at all: nothing, whatever the filter says.
        Of(_all, Raised(_door, 500)).ShouldBeNull();
        Of(_all, Event(_door)).ShouldBeNull();
        Of(_all).Of(State(_door)).ShouldBeNull();
        Of(_all).Of(Device(_door), _now).ShouldBeNull();

        _data.Rights.Only(_door, Alarms, Events, Devices);
        Of(_all, Raised(_door, 500)).ShouldNotBeNull();
        Of(_all, Raised(_other, 500)).ShouldBeNull();
        Of(_all, Raised(null, 500)).ShouldBeNull("an alarm of the site itself needs a right for the whole site");
        Of(_all, Event(_door)).ShouldNotBeNull();
        Of(_all, Event(_other)).ShouldBeNull();
        Of(_all, Event(null)).ShouldBeNull("a system event has a right of its own");
        Of(_all).Of(State(_door)).ShouldNotBeNull();
        Of(_all).Of(State(_other)).ShouldBeNull();
        Of(_all).Of(Device(_other), _now).ShouldBeNull();

        _data.Rights.Everything(Alarms, Events, Devices, SystemEvents);
        _data.Rights.Priorities = new(700, 1_000);
        Of(_all, Raised(null, 800)).ShouldNotBeNull();
        Of(_all, Raised(_door, 500)).ShouldBeNull("the right is for a range of priorities");
        Of(_all, Event(null)).ShouldNotBeNull();

        var guarded = Raised(_door, 800);
        _data.ForOthers.Add(guarded.BodyAs<AlarmTransitionBody>(_data).RuleId);
        Of(_all, guarded).ShouldBeNull("the alarm is for a group the identity is not in");
    }

    [Fact]
    public void FED_U_018_The_filter_chooses_alarms_by_priority_and_rule()
    {
        _data.Rights.Everything(Alarms);
        var (wanted, unwanted) = (Guid.NewGuid(), Guid.NewGuid());
        var range = new FederationFilter { Alarms = new() { MinPriority = 300, MaxPriority = 800, ExceptRules = [unwanted] } };
        Of(range, Raised(_door, 299)).ShouldBeNull();
        Of(range, Raised(_door, 300)).ShouldNotBeNull();
        Of(range, Raised(_door, 801)).ShouldBeNull();
        Of(range, Raised(_door, 500, unwanted)).ShouldBeNull();

        var one = new FederationFilter { Alarms = new() { OnlyRules = [wanted] } };
        Of(one, Raised(_door, 500, wanted)).ShouldNotBeNull();
        Of(one, Raised(_door, 500)).ShouldBeNull();
        _data.Rules.Keys.ShouldBeEmpty("no rule exists any more: one that was chosen still counts by its id");
        Of(new FederationFilter(), Raised(_door, 500, wanted)).ShouldBeNull("no alarms were chosen");

        // Who was told about an alarm stays here.
        Of(_all, Record("alarm.notificationStatus", _door, new AlarmNotificationStatusBody(Guid.NewGuid(), "M. Fati", "mail", "sent"))).ShouldBeNull();
    }

    [Fact]
    public void FED_U_019_The_filter_chooses_events_by_name_and_severity()
    {
        _data.Rights.Everything(Events);
        FederationFilter Names(string[]? only, string[] except, Severity min = Severity.Unknown) => new() { Events = new() { Only = only, Except = except, MinSeverity = min } };
        Of(Names(null, []), Event(_door, "accessEvents.denied")).ShouldNotBeNull();
        Of(Names(["accessEvents.denied"], []), Event(_door, "accessEvents.denied")).ShouldNotBeNull();
        Of(Names(["accessEvents.denied"], []), Event(_door, "accessEvents.deniedTwice")).ShouldBeNull();
        Of(Names(["armable.*"], []), Event(_door, "armable.armed")).ShouldNotBeNull();
        Of(Names(["armable.*"], []), Event(_door, "armableZone.armed")).ShouldBeNull();
        Of(Names([], []), Event(_door, "armable.armed")).ShouldBeNull();
        Of(Names(["accessEvents.*"], ["accessEvents.granted"]), Event(_door, "accessEvents.granted")).ShouldBeNull();
        Of(Names(null, [], Severity.Fault), Event(_door, severity: Severity.Warning)).ShouldBeNull();
        Of(Names(null, [], Severity.Warning), Event(_door, severity: Severity.Warning)).ShouldNotBeNull();
        Of(new FederationFilter(), Event(_door)).ShouldBeNull("no events were chosen");
    }

    [Fact]
    public void FED_U_020_A_state_carries_the_chosen_properties_and_always_the_overall_state()
    {
        _data.Rights.Everything(Devices);
        Of(new FederationFilter()).Of(State(_door)).ShouldBeNull();
        var bare = Of(new FederationFilter { States = new() }).Of(State(_door)).Read<StateDocument>();
        (bare.Overall, bare.Connectivity, bare.Properties.Count).ShouldBe((OverallState.Warning, Connectivity.Online, 0));
        var chosen = Of(new FederationFilter { States = new() { Properties = ["doorPosition.open"] } }).Of(State(_door)).Read<StateDocument>();
        chosen.Properties.Keys.ShouldBe(["doorPosition.open"]);
        chosen.Properties["doorPosition.open"].Value!.Value.AsBool().ShouldBeTrue();
    }

    [Fact]
    public async Task FED_U_021_Personal_data_leaves_the_site_only_when_the_filter_and_the_rights_allow_it()
    {
        _data.Rights.Everything(Alarms, Events, Devices, SystemEvents);
        _data.Rules["door.forced"] = LocalizedName.Of("Door forced");
        _data.Definitions.Add(SystemEventDefinition.Create("identity.userLocked", Severity.Warning, [], ("user", "string"), ("count", "integer")).About("user"));
        var operatorId = (await _data.Users.CreateAsync(new NewUser("mf", "M. Fati"), null, null!, TestContext.Current.CancellationToken)).ShouldBeSuccess();
        var alarm = Raised(_door, 500, actor: operatorId.Value, comment: "Ms Secret lost her card");
        _data.Alarms.Add(Open(AlarmId.From(alarm.BodyAs<AlarmTransitionBody>(_data).Id), "Ms Secret forced the door"));
        LogRecord[] records =
        [
            alarm,
            Event(_door, "accessEvents.denied", payload: new() { ["holder"] = WpValue.String("Ms Secret"), ["holderRef"] = WpValue.String("Secret-7"), ["reason"] = WpValue.String("expired") }, personal: ["holder"]),
            Event(null, "identity.userLocked", payload: new() { ["user"] = WpValue.String("Ms Secret"), ["count"] = WpValue.Int(3) }),
            Event(null, "operator.note", EventCategory.Operator, payload: new() { ["text"] = WpValue.String("Ms Secret called") }, by: operatorId.Value),
        ];
        string[] Sent(FederationFilter filter) => [.. records.Select(r => Of(filter, r)).Append(Of(filter).Of(_data.Alarms[0])).Append(Of(filter).Of(State(_door))).Select(i => i.ShouldNotBeNull().Document.ToStringUtf8())];

        // Switched off, or switched on for an identity that may not see it: the same.
        var with = _all with { PersonalData = true };
        foreach (var filter in new[] { _all, with })
        {
            foreach (var document in Sent(filter))
            {
                document.ShouldNotContain("Secret");
                document.ShouldNotContain("Fati");
            }
        }

        var bare = Of(_all, alarm).Read<AlarmDocument>();
        (bare.By, bare.Text, bare.TitleKey, bare.TitleArgs["name"]).ShouldBe((new OperatorDocument(null), null, "alarms.title", "Door forced"));
        var denied = Of(_all, records[1]).Read<EventDocument>();
        (denied.Payload.Keys, denied.TitleArgs.Keys).ShouldSatisfyAllConditions(k => k.Item1.ShouldBe(["reason"]), k => k.Item2.ShouldBe(["reason", "device"], ignoreOrder: true));
        Of(_all, records[2]).Read<EventDocument>().Payload.Keys.ShouldBe(["count"]);

        // For one device: what belongs to the whole site still stays.
        _data.Rights.Only(_door, Personal);
        Of(_all, alarm).Read<AlarmDocument>().Text.ShouldBeNull();
        var full = Of(with, alarm).Read<AlarmDocument>();
        (full.By, full.Text, full.TitleArgs["name"]).ShouldBe((new OperatorDocument("M. Fati"), "Ms Secret lost her card", "Ms Secret forced the door"));
        var holder = Of(with, records[1]).Read<EventDocument>();
        (holder.Payload["holder"].AsString(), holder.PersonalFields).ShouldSatisfyAllConditions(h => h.Item1.ShouldBe("Ms Secret"), h => h.Item2.ShouldBe(["holder", "holderRef"]));
        Of(with).Of(State(_door)).Read<StateDocument>().Properties["accessEvents.lastHolder"].Value!.Value.AsString().ShouldBe("Ms Secret");
        Of(with, records[3]).ShouldNotBeNull().Document.ToStringUtf8().ShouldNotContain("Secret");
    }

    [Fact]
    public void FED_U_093_Nothing_personal_is_left_in_any_part_of_an_event()
    {
        _data.Rights.Everything(Events, SystemEvents);
        _data.Rights.Only(_door, Personal);
        using var json = System.Text.Json.JsonDocument.Parse("""{"zone":{"last":{"holderRef":"Secret-7","at":5}},"count":2}""");
        var deep = WpValue.Object(json.RootElement.Clone());
        var nested = Event(_other, payload: new() { ["visit"] = deep, ["visits"] = WpValue.List([deep]), ["count"] = WpValue.Int(3) });
        var document = Of(_all with { PersonalData = true }, nested).ShouldNotBeNull();
        document.Document.ToStringUtf8().ShouldNotContain("Secret");
        var read = document.Read<EventDocument>();
        read.Payload.Keys.ShouldBe(["visit", "visits", "count"]);
        read.Payload["visit"].AsObject().GetProperty("zone").GetProperty("last").GetProperty("at").GetInt32().ShouldBe(5);
        read.TitleArgs.Keys.ShouldBe(["count", "device"], ignoreOrder: true);
        read.PersonalFields.ShouldBeEmpty("nothing personal is in it");

        // A system event that nobody here knows any more: nobody can say what is in it.
        var unknown = Event(null, "gone.lentKey", payload: new() { ["to"] = WpValue.String("Ms Secret"), ["count"] = WpValue.Int(1) });
        var bare = Of(_all with { PersonalData = true }, unknown).Read<EventDocument>();
        (bare.Kind, bare.Payload.Count, bare.TitleArgs.Count).ShouldBe(("gone.lentKey", 0, 0));

        // With the right all of it goes, and it says which parts are personal.
        _data.Rights.Everything(Personal);
        var with = _all with { PersonalData = true };
        Of(with, unknown).Read<EventDocument>().PersonalFields.ShouldBe(["to", "count"], ignoreOrder: true);
        Of(with, nested).Read<EventDocument>().PersonalFields.ShouldBe(["visit", "visits"], ignoreOrder: true);
        Of(_all, unknown).Read<EventDocument>().PersonalFields.ShouldBeEmpty();
    }

    [Fact]
    public void FED_U_094_What_went_out_with_the_right_to_personal_data_says_so()
    {
        _data.Rights.Everything(Alarms, Devices, Personal);
        var with = _all with { PersonalData = true };
        Of(with, Raised(_door, 500)).Read<AlarmDocument>().Personal.ShouldBeTrue();
        Of(_all, Raised(_door, 500)).Read<AlarmDocument>().Personal.ShouldBeFalse();
        Of(with).Of(Open(AlarmId.New(), "x")).Read<AlarmDocument>().Personal.ShouldBeTrue();

        // Nobody here knows this type: each of its properties can be personal, whatever another type says about them.
        _data.Types[new(TypeId.FromTrusted("ac.gate"), new SemVersion(1, 0, 0))] = DoorType();
        Of(with).Of(State(_door)).Read<StateDocument>().PersonalProperties.ShouldBe(["doorPosition.open", "accessEvents.lastHolder"], ignoreOrder: true);
        Of(_all).Of(State(_door)).Read<StateDocument>().PersonalProperties.ShouldBeEmpty("it was taken out already");
        _data.Types[_type] = DoorType();
        Of(with).Of(State(_door)).Read<StateDocument>().PersonalProperties.ShouldBe(["accessEvents.lastHolder"]);
    }

    [Fact]
    public void FED_U_022_An_item_says_which_record_it_is_when_it_was_and_where_it_comes_from()
    {
        _data.Rights.Everything(Alarms);
        var site = Guid.NewGuid();
        var outgoing = new Outgoing(_data.Of(new LocalSite(() => (SiteId.From(site), "plant"), () => false, "plant-1", "1")), _all, new Sight(_data.Rights, _data, UserId.New(), _now), ErasedBefore.Nothing);
        var record = Raised(_door, 500);
        var item = outgoing.Of(record).ShouldNotBeNull();
        (item.Kind, item.Id, item.At).ShouldBe(("alarm", record.Envelope.Id.ToString("D"), record.Envelope.Ts.ToUnixTimeMilliseconds()));
        item.SitePath.ShouldBe([site.ToString("D")]);
        (item.Read<AlarmDocument>().Change, item.Read<AlarmDocument>().State).ShouldBe(("raised", AlarmHistoryState.Active));
    }

    [Fact]
    public void FED_U_091_A_filter_is_checked_and_known_to_be_wider_than_another()
    {
        FilterRules.Check(_all).ShouldBeNull();
        FederationFilter[] wrong =
        [
            new() { Alarms = new() { MinPriority = 0 } }, new() { Alarms = new() { MinPriority = 500, MaxPriority = 499 } }, new() { Alarms = new() { ExceptRules = null! } },
            new() { Events = new() { Only = ["Access Events"] } }, new() { Events = new() { Except = ["*"] } }, new() { Events = new() { Except = [null!] } },
            new() { States = new() { Properties = null! } }, new() { States = new() { Properties = [.. Enumerable.Range(0, 201).Select(i => $"a.b{i}")] } },
            new() { EventsPerSecond = 0 }, new() { StatesPerSecond = 5_001 },
        ];
        wrong.Select(FilterRules.Check).ShouldAllBe(e => e != null);

        var rule = Guid.NewGuid();
        var narrow = new FederationFilter
        {
            Alarms = new() { MinPriority = 300, MaxPriority = 800, OnlyRules = [rule], ExceptRules = [Guid.NewGuid()] },
            Events = new() { Only = ["armable.*"], Except = ["armable.armed"], MinSeverity = Severity.Warning },
            States = new() { Properties = ["doorPosition.open"] },
        };
        var (alarms, events) = (narrow.Alarms!, narrow.Events!);
        FilterRules.Widens(null, new FederationFilter()).ShouldBeTrue("the first choice is always proved");
        FederationFilter[] wider =
        [
            narrow with { PersonalData = true }, narrow with { Health = true }, narrow with { EventsPerSecond = 201 }, narrow with { Alarms = alarms with { MinPriority = 299 } },
            narrow with { Alarms = alarms with { MaxPriority = 801 } }, narrow with { Alarms = alarms with { OnlyRules = null } }, narrow with { Alarms = alarms with { ExceptRules = [] } },
            narrow with { Events = events with { Only = null } }, narrow with { Events = events with { Only = ["armable.*", "lock.*"] } }, narrow with { Events = events with { Except = [] } },
            narrow with { Events = events with { MinSeverity = Severity.Normal } }, narrow with { States = new() { Properties = ["doorPosition.open", "lock.locked"] } },
        ];
        wider.ShouldAllBe(w => FilterRules.Widens(narrow, w));
        wider.ShouldAllBe(w => !FilterRules.Widens(w, narrow));
        FilterRules.Widens(narrow, FilterRules.Read(FilterRules.Write(narrow))!).ShouldBeFalse();
        FilterRules.Widens(narrow, new FederationFilter()).ShouldBeFalse();
        FilterRules.Widens(new FederationFilter(), narrow).ShouldBeTrue();
    }

    private Outgoing Of(FederationFilter filter) => new(_data.Of(_site), filter, new Sight(_data.Rights, _data, UserId.New(), _now), ErasedBefore.Nothing);

    private Item? Of(FederationFilter filter, LogRecord record) => Of(filter).Of(record);

    private LogRecord Record<T>(string kind, DeviceId? device, T body) =>
        new(1, new LogEnvelope(Guid.CreateVersion7(), kind, _now, null, 0, device, null, RecordOrigin.System, RecordCorrelation.None, _data.SerializeBody(kind, body)));

    private LogRecord Raised(DeviceId? device, int priority, Guid? rule = null, Guid? actor = null, string? comment = null) => Record(comment is null ? "alarm.raised" : "alarm.commented", device, new AlarmTransitionBody(
        Guid.CreateVersion7(), rule ?? Guid.NewGuid(), "door.forced", 1, AlarmHistoryState.Active, priority, priority, 1, _now, _now, device?.Value, Actor: new History.Contracts.AlarmActor(actor, null, null),
        Detail: comment is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(new { text = comment })));

    private LogRecord Event(DeviceId? device, string kind = "doorPosition.forced", EventCategory? category = null, Severity severity = Severity.Warning,
        Dictionary<string, WpValue>? payload = null, string[]? personal = null, Guid? by = null)
    {
        var record = Record(device is null ? "sysevent" : "event", device, new { });
        payload ??= [];
        (string, object?)[] args = [.. payload.Where(p => personal?.Contains(p.Key) != true).Select(p => (p.Key, (object?)(p.Value.TryAsString(out var text) ? text : "3")))];
        _data.Journal[record.Envelope.Id] = new JournalEvent(
            record.Envelope.Id, 1, kind, category ?? (device is null ? EventCategory.System : EventCategory.Device), severity, null, _now, device is { } d ? new EventSource(d.Value, false, "Main door", "ac.door", null, [], null, []) : null,
            by is null ? RecordOrigin.System : new RecordOrigin(RecordOriginType.User, by), payload, Message.Of("events.some.title", device is null ? args : [.. args, ("device", "Main door")]), RecordCorrelation.None, personal ?? []);
        return record;
    }

    private static Alarm Open(AlarmId id, string title) => new()
    {
        Id = id, RuleId = AlarmRuleId.New(), RuleVersion = 1, RuleKey = "door.forced", Source = new AlarmSource(_door), Partition = 0, State = AlarmState.Active, Priority = 500, InitialPriority = 500,
        Title = Message.Of("alarms.title", ("name", title)), RaisedAt = _now, LastOccurrenceAt = _now,
    };

    private static DeviceState State(DeviceId device) => new(
        device.Value, EntityKind.Device, _type,
        new Dictionary<PropertyPath, PropertyState>
        {
            [PropertyPath.FromTrusted("doorPosition.open")] = Value("doorPosition.open", WpValue.Bool(true)),
            [PropertyPath.FromTrusted("accessEvents.lastHolder")] = Value("accessEvents.lastHolder", WpValue.String("Ms Secret")),
            [PropertyPath.FromTrusted("lock.locked")] = Value("lock.locked", WpValue.Bool(false)),
        },
        new HealthState(Connectivity.Online, [], null, _now, _now), new StateSummary(OverallState.Warning, OverallState.Warning, null, new Dictionary<PropertyPath, Severity>()), false,
        new Dictionary<EventPath, LastEvent>(), 1, _now);

    private static PropertyState Value(string path, WpValue value) => new(PropertyPath.FromTrusted(path), value, Quality.Good, _now, _now, _now, 1, null);

    /// <summary>Its last holder is personal, as an event of the same capability declares it.</summary>
    private static DeviceTypeDefinition DoorType() => new()
    {
        Ref = _type, Role = TypeRole.Device, Category = Category.AccessControl, Source = "standard", Lineage = [_type], Capabilities = new Dictionary<CapabilityId, CapabilityUseDefinition>(),
        Properties = new[] { Property("doorPosition.open", "bool"), Property("accessEvents.lastHolder", "string") }.ToDictionary(d => d.Path),
        Commands = new Dictionary<CommandPath, CommandDefinition>(),
        Events = new Dictionary<EventPath, EventDefinition>
        {
            [EventPath.FromTrusted("accessEvents.granted")] = new(EventPath.FromTrusted("accessEvents.granted"), Severity.Normal, _noSchema, ["lastHolder"]),
        },
        Attributes = _noSchema, AllowedChildTypes = [], LicenceClass = LicenceClass.Full, Display = new TypeDisplay("door", "door", string.Empty), StateOverrides = [], DefaultAlarmRules = [], DefaultLinks = [],
    };

    private static PropertyDefinition Property(string path, string type) => new(PropertyPath.FromTrusted(path), type, [], null, null, null, null, null, null, false, new HistoryPolicy("none"), null, null, null);

    private static Device Device(DeviceId id) => new(id, _type, TestIds.Server(1), null, "1", null, "Door 1", TestIds.Location(1), [], new Dictionary<string, WpValue>(),
        new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, _now, 1);
}
