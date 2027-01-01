using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Shouldly;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Commands.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>From records to start requests (spec AUT §6).</summary>
public sealed class TriggerTests : IDisposable
{
    private static readonly JsonTypeInfo<AlarmTransitionBody> _alarmJson = (JsonTypeInfo<AlarmTransitionBody>)new JsonSerializerOptions(AutomationRecords.Json)
    { TypeInfoResolver = new DefaultJsonTypeInfoResolver() }.GetTypeInfo(typeof(AlarmTransitionBody));

    private readonly Harness _h = new();
    private long _sequence;

    public void Dispose() => _h.Dispose();

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private LogRecord Record<T>(string kind, DeviceId device, T body, RecordCorrelation? corr = null) => new(++_sequence, new LogEnvelope(Guid.CreateVersion7(), kind,
        _h.Time.GetUtcNow().AddMilliseconds(_sequence), null, Partitioning.Of(device), device, null, RecordOrigin.System, corr ?? RecordCorrelation.None, _h.Records.SerializeBody(kind, body)));

    private LogRecord Event(DeviceId device, string path, Dictionary<string, WpValue>? payload = null, bool replayed = false) =>
        Record(RecordKinds.Event, device, new EventRecordBody(path, payload ?? [], Severity.Alarm, replayed));

    private LogRecord Property(DeviceId device, string path, WpValue value, WpValue? before) => Record(RecordKinds.Property, device, new PropertyRecordBody(path, value, Quality.Good, before));

    private List<StartRequestedBody> Requests(params LogRecord[] batch) =>
        [.. Enumerable.Range(0, batch.Length).SelectMany(i => _h.Subscriber.Requests(batch, i)).Select(e => _h.Records.DeserializeBody<StartRequestedBody>(e.Kind, e.Body))];

    private JsonObject Property(string condition, string types = "ac.door") => _h.Document(d =>
    {
        d["trigger"] = new JsonObject { ["kind"] = "property", ["scope"] = new JsonObject { ["types"] = new JsonArray(types) }, ["condition"] = condition };
    });

    [Fact]
    public async Task AUT_U_026_An_event_of_a_device_in_the_scope_asks_for_a_run_with_what_happened()
    {
        var id = await _h.PublishAsync(_h.Document(d => d["trigger"]!["condition"] = "trigger.event == 'doorPosition.forced' || trigger.payload.openFor > duration('PT30S')"));

        var forced = Event(_h.DoorA1, "doorPosition.forced");
        var envelope = _h.Subscriber.Requests([forced], 0).ShouldHaveSingleItem();
        envelope.Validate(LogStream.Log).IsSuccess.ShouldBeTrue();
        (envelope.Dev, envelope.P, envelope.Corr.AutomationRun!.Value.Value).ShouldBe((_h.DoorA1, forced.Envelope.P, envelope.Id));
        var body = _h.Records.DeserializeBody<StartRequestedBody>(envelope.Kind, envelope.Body);
        (body.Automation, body.Version, body.At).ShouldBe((id, 3, forced.Envelope.Ts));
        body.Trigger["device"].AsString().ShouldBe(_h.DoorA1.Value.ToString());
        body.Trigger["location"].AsString().ShouldBe(_h.BuildingA.Value.ToString());
        body.Trigger["severity"].AsString().ShouldBe("alarm");

        Requests(Event(_h.DoorB, "doorPosition.forced")).ShouldBeEmpty("another building");
        Requests(Event(_h.DoorA1, "doorPosition.closedAgain")).ShouldBeEmpty("another event");
        Requests(Event(_h.DoorA1, "doorPosition.heldOpen", new() { ["openFor"] = WpValue.Duration(TimeSpan.FromSeconds(10)) })).ShouldBeEmpty("too short");
        Requests(Event(_h.DoorA1, "doorPosition.heldOpen", new() { ["openFor"] = WpValue.Duration(TimeSpan.FromSeconds(40)) })).ShouldHaveSingleItem();
        Requests(Event(_h.DoorA1, "doorPosition.forced", replayed: true)).ShouldBeEmpty("a host sent it long after it happened");

        await _h.PublishAsync(_h.Document(d => { d["key"] = "off"; d["enabled"] = false; }));
        Requests(Event(_h.DoorA1, "doorPosition.forced")).ShouldHaveSingleItem("the one that is off does not start");
    }

    [Fact]
    public async Task AUT_U_027_A_condition_on_a_property_starts_when_it_becomes_true()
    {
        await _h.PublishAsync(Property("device.doorPosition.position == 'open'"));
        WpValue open = WpValue.Enum("open"), closed = WpValue.Enum("closed");

        Requests(Property(_h.DoorA1, "doorPosition.position", open, closed)).ShouldHaveSingleItem();
        Requests(Property(_h.DoorA1, "doorPosition.position", open, open)).ShouldBeEmpty("only its quality changed");
        Requests(Property(_h.DoorA1, "doorPosition.position", closed, open)).ShouldBeEmpty();
        Requests(Property(_h.DoorA1, "doorPosition.position", open, null)).ShouldBeEmpty("the first value of a new device is no change");
        Requests(Property(_h.ZoneB, "doorPosition.position", open, closed)).ShouldBeEmpty("not in the scope");
        _h.Compile(Property("inSchedule('office-hours')")).Problems.Lines().ShouldBe(["aut.trigger.no_property /trigger/condition"]);
    }

    [Fact]
    public async Task AUT_U_234_The_clearing_of_personal_data_is_no_change_of_a_property()
    {
        await _h.PublishAsync(Property("device.doorPosition.position == 'open'"));
        var open = WpValue.Enum("open");

        Requests(Record(RecordKinds.PropertyCleared, _h.DoorA1, new PropertyClearedBody("doorPosition.position", _h.Time.GetUtcNow(), open))).ShouldBeEmpty();
        Requests(Property(_h.DoorA1, "doorPosition.position", open, WpValue.Enum("closed"))).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AUT_U_028_A_change_of_an_alarm_starts_by_rule_priority_and_device()
    {
        var rule = Guid.NewGuid();
        await _h.PublishAsync(_h.Document(d => d["trigger"] = Json($$$"""
            {"kind":"alarm","transitions":["raised","closed"],"rules":["{{{rule}}}"],"minPriority":800,"scope":{"locationsSubtree":["{{{_h.BuildingA.Value}}}"]},"condition":"trigger.transition == 'raised' || trigger.priority == 900"}
            """)));
        LogRecord Alarm(string kind, DeviceId device, int priority, Guid? of = null) => Record(kind, device,
            new AlarmTransitionBody(Guid.NewGuid(), of ?? rule, "std.forced", 1, AlarmHistoryState.Active, priority, priority, 1, _h.Time.GetUtcNow(), _h.Time.GetUtcNow(), device.Value));
        _h.Records.Register("alarm.raised", 1, _alarmJson);
        _h.Records.Register("alarm.closed", 1, _alarmJson);

        var values = Requests(Alarm("alarm.raised", _h.DoorA1, 850)).ShouldHaveSingleItem().Trigger;
        (values["transition"].AsString(), values["priority"].AsInt(), values["ruleKey"].AsString()).ShouldBe(("raised", 850, "std.forced"));
        Requests(Alarm("alarm.raised", _h.DoorA1, 700)).ShouldBeEmpty();
        Requests(Alarm("alarm.raised", _h.DoorB, 850)).ShouldBeEmpty();
        Requests(Alarm("alarm.raised", _h.DoorA1, 850, Guid.NewGuid())).ShouldBeEmpty();
        Requests(Alarm("alarm.closed", _h.DoorA1, 850)).ShouldBeEmpty();
        Requests(Alarm("alarm.closed", _h.DoorA1, 900)).ShouldHaveSingleItem();

        // Raised by a run: what starts from it is part of its chain, so that automations cannot start each other for ever.
        var (run, raised) = (AutomationRunId.New(), Alarm("alarm.raised", _h.DoorA1, 850));
        Requests(raised with { Envelope = raised.Envelope with { Corr = new RecordCorrelation(AutomationRun: run) } }).ShouldHaveSingleItem().Cause.ShouldBe(run);
    }

    [Fact]
    public async Task AUT_U_029_The_end_of_a_command_starts_by_command_and_outcome_and_names_the_run_that_sent_it()
    {
        await _h.PublishAsync(_h.Document(d => d["trigger"] = Json("""{"kind":"commandResult","commands":["doorMode.setMode"],"outcomes":["failed","timedOut"]}""")));
        var run = AutomationRunId.New();
        LogRecord Ends(string kind, string path)
        {
            var id = CommandId.New();
            _h.Commands.Known[id] = new Command
            {
                Id = id,
                Target = _h.DoorA1,
                Path = CommandPath.FromTrusted(path),
                Arguments = new Dictionary<string, WpValue>(),
                EffectiveRisk = Risk.Normal,
                Priority = CommandPriority.Normal,
                Issuer = new CommandIssuer.Automation(AutomationId.New(), run, _h.Robot),
                Timeout = TimeSpan.FromSeconds(1),
                ExpiresAt = default,
                State = CommandState.Failed,
                RequestedAt = default,
            };
            return Record(RecordKinds.Event, _h.DoorA1, new EventRecordBody("x.y", new Dictionary<string, WpValue>(), Severity.Normal), new RecordCorrelation(id, null, run))
                is var r ? r with { Envelope = r.Envelope with { Kind = kind } } : r;
        }

        var request = Requests(Ends("command.failed", "doorMode.setMode")).ShouldHaveSingleItem();
        (request.Cause, request.Trigger["outcome"].AsString(), request.Trigger["command"].AsString()).ShouldBe((run, "failed", "doorMode.setMode"));
        Requests(Ends("command.succeeded", "doorMode.setMode")).ShouldBeEmpty();
        Requests(Ends("command.failed", "lockable.lock")).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_035_A_replay_asks_for_the_same_runs_and_another_automation_for_another_one()
    {
        await _h.PublishAsync(_h.Document());
        await _h.PublishAsync(_h.Document(d => d["key"] = "second"));
        var record = Event(_h.DoorA1, "doorPosition.forced");
        var live = _h.Subscriber.Requests([record], 0).Select(e => (e.Id, e.Ts, JsonSerializer.Serialize(e.Body))).ToList();
        live.Select(e => e.Id).Distinct().Count().ShouldBe(2);
        _h.Time.Advance(TimeSpan.FromMinutes(3));

        var context = new PartitionContext(record.Envelope.P, null) { IsRecovering = true, Now = _h.Time.GetUtcNow() };
        _h.Positions.RestoreCheckpoint(record.Envelope.P, record.Sequence - 1);
        _h.Subscriber.GetRecoveryCheckpoint(record.Envelope.P).ShouldBe(record.Sequence - 1);
        _h.Subscriber.OnRecords(context, [record]);

        context.TakeFollowUps()!.Select(e => (e.Id, e.Ts, JsonSerializer.Serialize(e.Body))).ShouldBe(live);
        _h.Subscriber.GetRecoveryCheckpoint(record.Envelope.P).ShouldBe(record.Sequence);
        _h.Positions.Position(record.Envelope.P).Log.ShouldBe(record.Sequence);
    }

    [Fact]
    public async Task AUT_U_094_Each_record_is_looked_at_with_the_states_of_its_moment_however_they_are_batched()
    {
        await _h.PublishAsync(Property("device.doorPosition.position == 'open' && device.lockable.lockState == 'unlocked'"));
        WpValue open = WpValue.Enum("open"), closed = WpValue.Enum("closed"), locked = WpValue.Enum("locked"), unlocked = WpValue.Enum("unlocked");

        // Unlocked, then opened, then closed: the condition became true once, at the second record. The states are those after the third.
        LogRecord[] records =
        [
            Property(_h.DoorA1, "lockable.lockState", unlocked, locked), Property(_h.DoorA1, "doorPosition.position", open, closed), Property(_h.DoorA1, "doorPosition.position", closed, open),
        ];
        _h.States.Set(_h.DoorA1, "lockable.lockState", unlocked);
        _h.States.Set(_h.DoorA1, "doorPosition.position", closed);
        var at = Requests(records).ShouldHaveSingleItem().At;
        at.ShouldBe(records[1].Envelope.Ts);

        // One by one, each with the states of its own moment: the same.
        List<DateTimeOffset> single = [];
        _h.States.Set(_h.DoorA1, "doorPosition.position", closed);
        single.AddRange(Requests(records[0]).Select(r => r.At));
        _h.States.Set(_h.DoorA1, "doorPosition.position", open);
        single.AddRange(Requests(records[1]).Select(r => r.At));
        _h.States.Set(_h.DoorA1, "doorPosition.position", closed);
        single.AddRange(Requests(records[2]).Select(r => r.At));
        single.ShouldBe([at]);

        // True for one record only, in the middle of a batch: seen all the same.
        LogRecord[] brief = [Property(_h.DoorA1, "doorPosition.position", open, closed), Property(_h.DoorA1, "lockable.lockState", locked, unlocked)];
        _h.States.Set(_h.DoorA1, "doorPosition.position", open);
        _h.States.Set(_h.DoorA1, "lockable.lockState", locked);
        Requests(brief).ShouldHaveSingleItem().At.ShouldBe(brief[0].Envelope.Ts);
    }

    [Fact]
    public async Task AUT_U_095_Personal_fields_only_for_an_identity_that_may_see_them()
    {
        await _h.PublishAsync(_h.Document(d =>
        {
            d["trigger"]!["events"] = new JsonArray("accessEvents.granted");
            d["nodes"]![2]!["value"] = "trigger.deviceName";
        }));
        var fields = _h.PersonalFields("ac.door", "accessEvents.granted");
        fields.ShouldNotBeEmpty();
        var payload = new Dictionary<string, WpValue> { [fields[0]] = WpValue.String("Jane Doe"), ["direction"] = WpValue.String("in") };

        Requests(Event(_h.DoorA1, "accessEvents.granted", payload)).Single().Trigger["payload." + fields[0]].AsString().ShouldBe("Jane Doe");
        _h.Rights.Denied.Add((_h.Robot, "operate.personalData.view", _h.DoorA1));
        var without = Requests(Event(_h.DoorA1, "accessEvents.granted", payload)).Single().Trigger;
        without.Keys.ShouldNotContain("payload." + fields[0]);
        without["payload.direction"].AsString().ShouldBe("in");
    }

    [Fact]
    public void AUT_U_233_Personal_data_of_a_property_is_not_known_without_the_right()
    {
        const string LastAccess = "accessEvents.lastAccess";
        var jane = WpValue.Object(JsonSerializer.SerializeToElement(new { result = "granted", holderName = "Jane Doe" }));
        _h.States.Set(_h.DoorA1, LastAccess, jane);
        var trigger = new Dictionary<string, WpValue> { ["device"] = WpValue.String(_h.DoorA1.Value.ToString("D")) };
        string Seen(params UserId[] readers)
        {
            _h.Devices.Of(trigger, _h.Time.GetUtcNow(), readers).ShouldNotBeNull().TryGetMember(LastAccess, out var value).ShouldBeTrue();
            return value.ToString();
        }

        Seen(_h.Robot).ShouldContain("Jane Doe");
        _h.Rights.Denied.Add((_h.Robot, "operate.personalData.view", _h.DoorA1));
        Seen(_h.Robot).ShouldContain("granted");
        Seen(_h.Robot).ShouldNotContain("holderName", customMessage: "there is no text to compare with");

        // In a dry run the tester reads the values: both must have the right.
        Seen(_h.Alice).ShouldContain("Jane Doe");
        Seen(_h.Alice, _h.Robot).ShouldNotContain("Jane Doe");
        _h.Rights.Denied.Clear();
        _h.Rights.Denied.Add((_h.Alice, "operate.personalData.view", _h.DoorA1));
        Seen(_h.Alice, _h.Robot).ShouldNotContain("Jane Doe");
    }

    [Fact]
    public async Task AUT_U_100_A_record_from_before_the_publish_does_not_start_the_automation()
    {
        // After a stop the node looks at records again; the automation was published after one of them.
        var before = Event(_h.DoorA1, "doorPosition.forced");
        _h.Time.Advance(TimeSpan.FromSeconds(1));
        await _h.PublishAsync(_h.Document());
        var after = Event(_h.DoorA1, "doorPosition.forced");

        Requests(before, after).ShouldHaveSingleItem().At.ShouldBe(after.Envelope.Ts);
    }

    [Fact]
    public async Task AUT_U_101_A_device_that_moves_while_the_scope_is_looked_at_counts_where_it_is_now()
    {
        await _h.PublishAsync(_h.Document());
        _h.Registry.During = () => _h.Registry.Move(_h.DoorA1, _h.BuildingB);

        Requests(Event(_h.DoorA1, "doorPosition.forced")).ShouldHaveSingleItem("asked just before the move");
        Requests(Event(_h.DoorA1, "doorPosition.forced")).ShouldBeEmpty("the old answer is not kept");
        _h.Registry.Move(_h.DoorA1, _h.BuildingA);
        Requests(Event(_h.DoorA1, "doorPosition.forced")).ShouldHaveSingleItem();
    }
}
