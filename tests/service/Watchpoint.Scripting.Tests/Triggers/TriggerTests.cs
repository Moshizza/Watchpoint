using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Triggers;
using Watchpoint.Scripting.Tests.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Triggers;

/// <summary>What starts a script, and what does not (SCR §8).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class TriggerTests : IDisposable
{
    private const string Position = "doorPosition.position";

    private readonly TriggerHarness _h = new();

    private SiteHarness Site => _h.Site;

    public void Dispose() => _h.Dispose();

    private static string[] Many(params string[] all) => all;

    private string[] Started() => [.. _h.Host.Take().Select(s => s.Handler)];

    [Fact]
    public async Task SCR_U_136_A_property_starts_a_script_when_its_value_is_another_one()
    {
        Site.Rights.Scopes[(Site.Robot, "operate.devices.view")] = new FakeRights.Some(new HashSet<DeviceId> { Site.DoorA, Site.DoorB }, new HashSet<LocationId> { Site.FloorA, Site.FloorB });
        _h.Script(("property", new { device = "Main entrance", property = Position }), ("property", new { scope = new { locations = Many("Building B") }, property = Position }));

        await _h.PropertyAsync(Site.DoorA, Position, WpValue.Enum("closed"), WpValue.Enum("open"));
        var (handler, told, depth) = _h.Host.Take().ShouldHaveSingleItem();
        (handler, depth).ShouldBe(("h0", 1));
        (told.GetProperty("property").GetString(), told.GetProperty("value").GetString(), told.GetProperty("previous").GetString(), told.GetProperty("quality").GetString())
            .ShouldBe((Position, "open", "closed", "good"));
        (told.GetProperty("source").GetProperty("name").GetString(), told.GetProperty("source").GetProperty("kind").GetString()).ShouldBe(("Main entrance", "device"));
        told.GetProperty("time").GetString().ShouldBe("2026-12-24T12:00:00.000Z");

        // The first value known, another quality only, another property, a device of no handler.
        await _h.PropertyAsync(Site.DoorA, Position, null, WpValue.Enum("open"));
        await _h.PropertyAsync(Site.DoorA, Position, WpValue.Enum("open"), WpValue.Enum("open"), Quality.Stale);
        await _h.PropertyAsync(Site.DoorA, "lockable.state", WpValue.Enum("a"), WpValue.Enum("b"));
        await _h.PropertyAsync(Site.Camera, Position, WpValue.Enum("closed"), WpValue.Enum("open"));
        Started().ShouldBeEmpty();

        // It had none for a moment: both are changes, and the second is not its first value.
        await _h.PropertyAsync(Site.DoorA, Position, WpValue.Enum("open"), WpValue.Null);
        await _h.PropertyAsync(Site.DoorA, Position, WpValue.Null, WpValue.Enum("closed"));
        _h.Host.Take().Select(t => (t.Told.GetProperty("previous").GetString(), t.Told.GetProperty("value").GetString())).ShouldBe([("open", null), (null, "closed")]);

        // A value that cannot be relied on is not told.
        await _h.PropertyAsync(Site.DoorB, Position, WpValue.Enum("closed"), WpValue.Enum("open"), Quality.Bad);
        var unsure = _h.Host.Take().ShouldHaveSingleItem();
        (unsure.Handler, unsure.Told.GetProperty("value").ValueKind, unsure.Told.GetProperty("quality").GetString()).ShouldBe(("h1", JsonValueKind.Null, "bad"));
    }

    [Fact]
    public async Task SCR_U_137_What_the_identity_may_not_see_now_starts_nothing()
    {
        _h.Script(("property", new { scope = new { types = Many("ac.door") }, property = Position }), ("event", new { path = Many("doorPosition.forced", "script.rooms.full") }),
            ("property", new { device = "Main entrance", property = WithHolder.Holder.Value }));
        async Task<string[]> AllAsync()
        {
            await _h.PropertyAsync(Site.DoorA, Position, WpValue.Enum("closed"), WpValue.Enum("open"));
            await _h.EventAsync(Site.DoorA, "doorPosition.forced");
            await _h.EventAsync(null, "script.rooms.full");
            await _h.PropertyAsync(Site.DoorA, WithHolder.Holder.Value, WpValue.String("Ana"), WpValue.String("Ben"));
            return Started();
        }

        (await AllAsync()).ShouldBeEmpty();
        Site.Rights.See(Site.Robot, Site.DoorA);
        (await AllAsync()).ShouldBe(["h0"]);
        Site.Rights.Grant(Site.Robot, "operate.events.view", Site.DoorA);
        (await AllAsync()).ShouldBe(["h0", "h1"]);
        Site.Rights.GrantAll(Site.Robot, "admin.systemEvents.view");
        (await AllAsync()).ShouldBe(["h0", "h1", "h1"]);
        Site.Rights.Grant(Site.Robot, "operate.personalData.view", Site.DoorA);
        (await AllAsync()).ShouldBe(["h0", "h1", "h1", "h2"]);

        // Taken away, and the user switched off: from the next record on.
        Site.Rights.See(Site.Robot, Site.DoorB);
        (await AllAsync()).ShouldBe(["h1", "h1"]);
        Site.Users.Change(Site.Robot, u => u with { Enabled = false });
        (await AllAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task SCR_U_138_An_event_is_told_without_what_is_personal_and_its_payload_is_compared()
    {
        Site.Rights.Grant(Site.Robot, "operate.events.view", Site.DoorA);
        Site.Rights.GrantAll(Site.Robot, "admin.systemEvents.view");
        _h.Script(("event", new { path = "script.rooms.full", payload = new { count = 12, open = true, room = "a" } }), ("event", new { path = "script.rooms.full", payload = new { guest = "Ana" } }),
            ("event", new { path = "script.rooms.full", scope = new { devices = Many("Main entrance") } }));
        var payload = new Dictionary<string, WpValue> { ["count"] = WpValue.Decimal(12.0m), ["open"] = WpValue.Bool(true), ["room"] = WpValue.Enum("a"), ["guest"] = WpValue.String("Ana") };

        await _h.EventAsync(null, "script.rooms.full", payload);
        var (handler, told, _) = _h.Host.Take().ShouldHaveSingleItem();
        handler.ShouldBe("h0", "what it may not see is not said by a match either, and the system is no device");
        (told.GetProperty("path").GetString(), told.GetProperty("severity").GetString(), told.GetProperty("source").GetProperty("kind").GetString()).ShouldBe(("script.rooms.full", "warning", "system"));
        told.GetProperty("payload").EnumerateObject().Select(f => f.Name).ShouldBe(["count", "open", "room"]);

        await _h.EventAsync(null, "script.rooms.full", new(payload) { ["count"] = WpValue.Int(13) });
        Started().ShouldBeEmpty();
        Site.Rights.GrantAll(Site.Robot, "operate.personalData.view");
        await _h.EventAsync(null, "script.rooms.full", payload);
        Started().ShouldBe(["h0", "h1"]);

        // One that a remote host sent much later starts nothing.
        _h.Script(("event", new { path = "doorPosition.forced" }));
        await _h.EventAsync(Site.DoorA, "doorPosition.forced", replayed: true);
        Started().ShouldBeEmpty();
    }

    [Fact]
    public async Task SCR_U_139_An_alarm_starts_a_script_as_it_was_at_that_moment()
    {
        var alarm = FakeAlarms.New(AlarmId.New(), "Forced", 300, Site.DoorA) with { State = AlarmState.Closed, Count = 9 };
        Site.Alarms.Alarms[alarm.Id] = alarm;
        Site.Rights.Grant(Site.Robot, AlarmPermissions.View, Site.DoorA);
        _h.Script(("alarm", new { transition = "raised", rule = "forced", minPriority = 200, maxPriority = 300 }), ("alarm", new { transition = Many("raised", "closed"), minPriority = 301 }),
            ("alarm", new { transition = "raised", rule = "other" }), ("alarm", new { transition = "raised", scope = new { devices = Many("Main entrance") } }));
        Task RaisedAsync(AlarmId id) => _h.RecordAsync("alarm.raised", new AlarmTransitionBody(id.Value, Guid.NewGuid(), "forced", 1, AlarmHistoryState.Active, 300, 300, 1, Site.Time.GetUtcNow(), Site.Time.GetUtcNow()), Site.DoorA);

        await RaisedAsync(alarm.Id);
        var started = _h.Host.Take();
        started.Select(s => s.Handler).ShouldBe(["h0", "h3"]);
        var told = started[0].Told;
        told.GetProperty("transition").GetString().ShouldBe("raised");
        var info = told.GetProperty("alarm");
        (info.GetProperty("state").GetString(), info.GetProperty("count").GetInt32(), info.GetProperty("title").GetString(), info.GetProperty("rule").GetString()).ShouldBe(("active", 1, "en: Forced", "forced"));

        // The audience of the alarm does not have it.
        Site.Alarms.Shows = (_, _) => false;
        await RaisedAsync(alarm.Id);
        Started().ShouldBeEmpty();

        // This node is behind the log for a moment.
        Site.Alarms.Shows = (_, _) => true;
        var late = AlarmId.New();
        var waiting = RaisedAsync(late);
        waiting.IsCompleted.ShouldBeFalse();
        Site.Alarms.Alarms[late] = alarm with { Id = late };
        Site.Time.Advance(TimeSpan.FromMilliseconds(50));
        await waiting;
        Started().ShouldBe(["h0", "h3"]);

        // It never knows it: the next ones are not held up.
        var unknown = RaisedAsync(AlarmId.New());
        while (!unknown.IsCompleted)
        {
            Site.Time.Advance(TimeSpan.FromMilliseconds(50));
        }

        await unknown;
        RaisedAsync(AlarmId.New()).IsCompleted.ShouldBeTrue();
        Started().ShouldBeEmpty();
        _h.MatchLog.Entries.ShouldHaveSingleItem().ShouldContain("alarm.raised");
    }

    [Fact]
    public async Task SCR_U_140_The_end_of_a_command_of_anybody_starts_a_script()
    {
        Site.Rights.See(Site.Robot, Site.DoorA);
        _h.Script(("commandResult", new { command = "lockable.unlock" }), ("commandResult", new { outcome = "failed" }), ("commandResult", new { outcome = "succeeded", scope = new { devices = Many("Main entrance") } }));
        var id = (await Site.Commands.RequestAsync(new CommandRequest(new CommandTargetSpec.Device(Site.DoorA), CommandPath.Parse("lockable.unlock").Value, default, new CommandIssuer.Script(ScriptId.New(), Site.Robot), null, null, null, null, null, null, null), TriggerHarness.Ct)).Value.Id;
        Site.Commands.Set(id, c => c with { CompletedAt = Site.Time.GetUtcNow(), Failure = new CommandFailure(FailureCategory.RefusedBySystem, "errors.common.forbidden", new Dictionary<string, string?> { ["permission"] = "x" }, null) });
        Task EndAsync(string kind) => _h.RecordAsync(kind, 0, Site.DoorA, command: id);

        await EndAsync(CommandRecordKinds.Failed);
        var started = _h.Host.Take();
        started.Select(s => s.Handler).ShouldBe(["h0", "h1"]);
        var told = started[0].Told;
        (told.GetProperty("id").GetGuid(), told.GetProperty("outcome").GetString(), told.GetProperty("succeeded").GetBoolean(), told.GetProperty("command").GetString()).ShouldBe((id.Value, "failed", false, "lockable.unlock"));
        told.GetProperty("error").GetProperty("code").GetString().ShouldBe(ScriptErrors.ApiForbidden);
        await EndAsync(CommandRecordKinds.Succeeded);
        Started().ShouldBe(["h0", "h2"]);
        await EndAsync(CommandRecordKinds.Queued);
        Started().ShouldBeEmpty();
    }

    [Fact]
    public async Task SCR_U_141_A_script_is_not_started_by_itself_and_a_chain_of_scripts_ends()
    {
        Site.Rights.GrantAll(Site.Robot, "admin.systemEvents.view");
        var script = _h.Script(("event", new { path = "script.rooms.full" }));
        ScriptCause By(Guid id, int depth) => new(ScriptId.From(id), ScriptRunId.New(), depth);

        await _h.EventAsync(null, "script.rooms.full", cause: By(script.ScriptId, 1));
        Started().ShouldBeEmpty();
        await _h.EventAsync(null, "script.rooms.full", cause: By(Guid.NewGuid(), 9));
        _h.Host.Take().ShouldHaveSingleItem().Depth.ShouldBe(TriggerCalls.MaxDepth);
        for (var i = 0; i < 3; i++)
        {
            await _h.EventAsync(null, "script.rooms.full", cause: By(Guid.NewGuid(), 10));
        }

        Started().ShouldBeEmpty();
        _h.CallLog.Entries.ShouldHaveSingleItem().ShouldContain(ScriptErrors.LimitChain);
        Site.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.EventAsync(null, "script.rooms.full", cause: By(Guid.NewGuid(), 10));
        _h.CallLog.Entries.Last().ShouldContain("for 3 things");
    }

    [Fact]
    public async Task SCR_U_142_What_does_not_fit_in_the_queue_of_a_script_is_dropped_and_told_and_the_others_go_on()
    {
        Site.Rights.GrantAll(Site.Robot, "admin.systemEvents.view");
        var filter = ("event", (object)new { path = "script.rooms.full" });
        var slow = _h.Script(new ScriptLimits { MaxQueued = 3, MaxConcurrent = 2 }, TimeSpan.FromSeconds(30), filter);
        var other = _h.Script(filter);
        for (var i = 0; i < 8; i++)
        {
            await _h.EventAsync(null, "script.rooms.full");
        }

        _h.Host.Invoked.Count(c => c.Call.ScriptId == slow.ScriptId).ShouldBe(5);
        _h.Host.Invoked.Count(c => c.Call.ScriptId == other.ScriptId).ShouldBe(8);
        _h.CallLog.Entries.ShouldHaveSingleItem().ShouldContain(ScriptErrors.LimitQueue);

        // Its calls ended: there is room again. What is too old for it does not start it.
        Started();
        var old = _h.Record(HistoryRecordKinds.SysEvent, new SysEventBody("script.rooms.full", new Dictionary<string, WpValue>()), null);
        await _h.EventAsync(null, "script.rooms.full");
        Started().Length.ShouldBe(2);
        Site.Time.Advance(TimeSpan.FromSeconds(31));
        await _h.Matcher.OnRecordAsync(old, TriggerHarness.Ct);
        _h.Host.Invoked.ShouldHaveSingleItem().Call.ScriptId.ShouldBe(other.ScriptId);
        _h.CallLog.Entries.Last().ShouldContain(ScriptErrors.EventStale);
    }

    [Fact]
    public async Task SCR_U_143_A_handler_that_never_starts_is_told_and_a_name_counts_once_the_site_has_it()
    {
        Site.Rights.GrantAll(Site.Robot, "operate.devices.view");
        _h.Script(("property", new { property = Position }), ("evnt", new { path = "a.b" }), ("event", new { }), ("property", new { device = "Side door", property = Position }));
        _h.TableLog.Entries.Count.ShouldBe(3);
        _h.Table.Current.Log.ShouldBe([RecordKinds.Property]);

        await _h.PropertyAsync(Site.DoorA, Position, WpValue.Enum("closed"), WpValue.Enum("open"));
        await _h.PropertyAsync(Site.DoorA, Position, WpValue.Enum("open"), WpValue.Enum("closed"));
        Started().ShouldBeEmpty();
        _h.MatchLog.Entries.ShouldHaveSingleItem().ShouldContain("Side door");

        var side = Site.Registry.Add("ac.door", "Side door", Site.FloorA);
        await _h.PropertyAsync(side, Position, WpValue.Enum("closed"), WpValue.Enum("open"));
        Started().ShouldBe(["h3"]);
        var asked = Site.Registry.Queries;
        await _h.PropertyAsync(Site.DoorB, Position, WpValue.Enum("closed"), WpValue.Enum("open"));
        Site.Registry.Queries.ShouldBe(asked, "the devices of a filter are looked for once, until they change");
    }
}
