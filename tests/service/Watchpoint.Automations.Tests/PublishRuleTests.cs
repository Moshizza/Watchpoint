using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Whom an automation acts for, what publishing it needs, and how it is stored (spec AUT §5, CFG §7.1).</summary>
public sealed class PublishRuleTests : IDisposable
{
    private const string SetMode = "commands.doorMode.setMode";

    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private static JsonObject Node(JsonObject document, int index) => document["nodes"]![index]!.AsObject();

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private JsonObject Off(Action<JsonObject>? change = null) => _h.Document(d =>
    {
        d["enabled"] = false;
        change?.Invoke(d);
    });

    [Fact]
    public async Task AUT_U_019_The_identity_is_a_script_user_that_can_act()
    {
        (await _h.ValidateAsync(_h.Document())).ShouldBeEmpty();
        async Task<object?> ReasonAsync(JsonObject document) =>
            (await _h.ValidateAsync(document)).Single(p => p is { Code: AutomationErrors.IdentityUnusable, Severity: ProblemSeverity.Error }).Args["reason"];

        (await ReasonAsync(_h.Document(d => d["identity"] = Guid.NewGuid().ToString()))).ShouldBe("not_found");
        var person = _h.Users.Add("Person", UserKind.Person);
        (await ReasonAsync(_h.Document(d => d["identity"] = person.Value.ToString()))).ShouldBe("not_script");
        _h.Users.Change(_h.Robot, u => u with { Enabled = false });
        (await ReasonAsync(_h.Document())).ShouldBe("disabled");
        _h.Users.Change(_h.Robot, u => u with { Enabled = true, ValidUntil = _h.Time.GetUtcNow() });
        (await ReasonAsync(_h.Document())).ShouldBe("disabled");
    }

    [Fact]
    public async Task AUT_U_020_The_identity_needs_the_right_on_every_device_a_command_reaches()
    {
        _h.Rights.Denied.Add((_h.Robot, SetMode, _h.DoorA2));
        var missing = (await _h.ValidateAsync(_h.Document())).ShouldHaveSingleItem();
        (missing.Severity, missing.Code, missing.Path).ShouldBe((ProblemSeverity.Error, AutomationErrors.IdentityMissingRights, "/nodes/0"));
        missing.Args["identity"].ShouldBe("Fire robot");
        missing.Args["permission"].ShouldBe(SetMode);
        missing.Args["count"].ShouldBe(1);
        missing.Args["devices"].ShouldBeOfType<List<string>>().ShouldBe([_h.DoorA2.Value.ToString()]);

        // Only the device of the trigger, one of the two: a warning, because which one is known in a run only.
        var ofTrigger = _h.Document(d => Node(d, 0)["target"] = Json("""{"deviceId":"{{trigger.device}}"}"""));
        (await _h.ValidateAsync(ofTrigger)).Lines().ShouldBe(["warning aut.identity.missing_rights /nodes/0"]);
        _h.Rights.Denied.Add((_h.Robot, SetMode, _h.DoorA1));
        (await _h.ValidateAsync(ofTrigger)).Lines().ShouldBe(["aut.identity.missing_rights /nodes/0"]);

        // A selector leaves out what its issuer may not see.
        _h.Rights.Denied.Clear();
        _h.Rights.Denied.Add((_h.Robot, "operate.devices.view", _h.DoorA1));
        (await _h.ValidateAsync(_h.Document())).Lines().ShouldBe(["aut.identity.missing_rights /nodes/0", "aut.identity.missing_rights /trigger"]);

        // A right that holds at night only.
        _h.Rights.Denied.Clear();
        _h.Rights.AtNightOnly.Add(_h.DoorA1);
        (await _h.ValidateAsync(_h.Document())).Lines().ShouldBe(["warning aut.identity.rights_by_calendar /nodes/0"]);
    }

    [Fact]
    public async Task AUT_U_098_The_identity_needs_the_right_to_see_what_starts_the_automation()
    {
        _h.Rights.Denied.Add((_h.Robot, "operate.devices.view", _h.DoorA1));
        JsonObject Other(string trigger) => _h.Document(d =>
        {
            d["trigger"] = Json(trigger);
            Node(d, 0)["target"] = Json($$"""{"deviceId":"{{_h.DoorB.Value}}"}""");
        });
        var hidden = (await _h.ValidateAsync(Other($$$"""{"kind":"event","events":["doorPosition.forced"],"scope":{"locationsSubtree":["{{{_h.BuildingA.Value}}}"]}}"""))).ShouldHaveSingleItem();
        (hidden.Severity, hidden.Code, hidden.Path).ShouldBe((ProblemSeverity.Error, AutomationErrors.IdentityMissingRights, "/trigger"));
        (hidden.Args["permission"], hidden.Args["count"]).ShouldBe(("operate.devices.view", 1));

        // Without a scope any alarm can start it: which devices is known in a run only.
        (await _h.ValidateAsync(Other("""{"kind":"alarm","transitions":["raised"]}"""))).ShouldBeEmpty();
        _h.Rights.Denied.Add((_h.Robot, "alarms.view", null));
        (await _h.ValidateAsync(Other("""{"kind":"alarm","transitions":["raised"]}"""))).ShouldHaveSingleItem().Args["permission"].ShouldBe("alarms.view");
    }

    [Fact]
    public async Task AUT_U_151_The_identity_sees_every_priority_an_alarm_can_start_it_with_when_it_is_published_and_when_it_starts()
    {
        System.Text.Json.Nodes.JsonObject ByAlarm(string priorities) => _h.Document(d => d["trigger"] =
            Json($$$"""{"kind":"alarm","transitions":["raised"],"scope":{"locationsSubtree":["{{{_h.BuildingA.Value}}}"]}{{{priorities}}}}"""));

        _h.Rights.Constraints[_h.DoorA1] = new GrantConstraints(Priorities: new PriorityRange(300, 700));
        (await _h.ValidateAsync(ByAlarm(""","minPriority":300,"maxPriority":700"""))).ShouldNotContain(p => p.Path == "/trigger");
        foreach (var beyond in new[] { string.Empty, ""","minPriority":299,"maxPriority":700""", ""","minPriority":300,"maxPriority":701""" })
        {
            var hidden = (await _h.ValidateAsync(ByAlarm(beyond))).Single(p => p.Path == "/trigger");
            (hidden.Severity, hidden.Code, hidden.Args["min"], hidden.Args["max"], hidden.Args["count"]).ShouldBe((ProblemSeverity.Error, AutomationErrors.IdentityPriorities, 300, 700, 1));
        }

        // On two doors: what it sees on both; when there is nothing, the right is missing.
        _h.Rights.Constraints[_h.DoorA2] = new GrantConstraints(Priorities: new PriorityRange(500, 900));
        var both = (await _h.ValidateAsync(ByAlarm(string.Empty))).Single(p => p.Path == "/trigger");
        (both.Args["min"], both.Args["max"], both.Args["count"]).ShouldBe((500, 700, 2));
        _h.Rights.Constraints[_h.DoorA2] = new GrantConstraints(Priorities: new PriorityRange(800, 900));
        (await _h.ValidateAsync(ByAlarm(string.Empty))).Single(p => p.Path == "/trigger").Code.ShouldBe(AutomationErrors.IdentityMissingRights);
        _h.Rights.Constraints.Remove(_h.DoorA2);

        // The grant can change after the publish.
        var automation = _h.Compile(ByAlarm(string.Empty)).Compiled!.Automation;
        _h.Identities.RefusalToStart(automation, _h.DoorA1, 299).ShouldBe(AutomationErrors.IdentityMissingRights);
        _h.Identities.RefusalToStart(automation, _h.DoorA1, 300).ShouldBeNull();
        _h.Identities.RefusalToStart(automation, _h.DoorA2, 1).ShouldBeNull();
    }

    [Fact]
    public async Task AUT_U_187_A_script_user_of_Watchpoint_itself_cannot_be_chosen_but_a_published_automation_that_has_it_goes_on()
    {
        var builtIn = _h.Users.Add(BuiltInUsers.AlarmActions, UserKind.Script);
        JsonObject With(bool enabled) => _h.Document(d => (d["identity"], d["enabled"]) = (builtIn.Value.ToString(), enabled));
        async Task<List<object?>> ReasonsAsync(JsonObject document, AutomationId? id = null) =>
            [.. (await _h.Documents.ValidateAsync(Harness.Entry(document, id: id?.Value), new Harness.View(_h.Alice), TestContext.Current.CancellationToken)).Where(p => p is { Code: AutomationErrors.IdentityUnusable, Severity: ProblemSeverity.Error }).Select(p => p.Args["reason"])];

        _h.Identities.ScriptUsers().Select(u => u.Id).ShouldBe([_h.Robot]);
        // Switched off too: else it could be switched on in a second step.
        (await ReasonsAsync(With(enabled: true))).ShouldBe(["reserved"]);
        (await ReasonsAsync(With(enabled: false))).ShouldBe(["reserved"]);

        var id = await _h.PublishAsync(_h.Document());
        (await ReasonsAsync(With(enabled: true), id)).ShouldBe(["reserved"]);
        await _h.PublishAsync(With(enabled: true), id);
        (await ReasonsAsync(With(enabled: true), id)).ShouldBeEmpty();
        (await ReasonsAsync(With(enabled: false), id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_185_A_command_that_names_no_devices_is_refused_instead_of_going_to_all()
    {
        JsonObject Doors(string selector) => _h.Document(d => Node(d, 0)["target"] = Json($$"""{"selector":{{selector}}}"""));

        (await _h.ValidateAsync(Doors("{}"))).Lines().ShouldBe(["aut.target.unlimited /nodes/0/target/selector"]);
        // Neither does a list with nothing in it.
        foreach (var list in new[] { "devices", "locationsSubtree", "types", "categories", "servers", "tagsAll", "tagsAny" })
        {
            (await _h.ValidateAsync(Doors($$"""{"{{list}}":[]}"""))).ShouldContain(p => p.Severity == ProblemSeverity.Error, list);
        }
    }

    [Fact]
    public async Task AUT_U_021_A_target_without_devices_or_with_some_that_lack_the_command_is_a_warning()
    {
        JsonObject Doors(string selector) => _h.Document(d => Node(d, 0)["target"] = Json($$"""{"selector":{{selector}}}"""));

        (await _h.ValidateAsync(Doors($$"""{"locationsSubtree":["{{Guid.NewGuid()}}"],"types":["ac.door"]}"""))).Lines().ShouldBe(["warning aut.target.empty /nodes/0/target"]);
        var mixed = (await _h.ValidateAsync(Doors($$"""{"locationsSubtree":["{{_h.BuildingB.Value}}"]}"""))).ShouldHaveSingleItem();
        (mixed.Severity, mixed.Code).ShouldBe((ProblemSeverity.Warning, AutomationErrors.CommandUnsupported));
        mixed.Args["devices"].ShouldBeOfType<List<string>>().ShouldBe([_h.ZoneB.Value.ToString()]);
    }

    [Fact]
    public async Task AUT_U_022_Who_publishes_must_be_able_to_give_every_right_of_the_identity()
    {
        _h.Rights.Refusal = new DelegationRefusal(PermissionCode.FromTrusted("commands.lockable.unlock"), "not_held");
        var refused = (await _h.ValidateAsync(_h.Document())).ShouldHaveSingleItem();
        (refused.Severity, refused.Code, refused.Path).ShouldBe((ProblemSeverity.Error, AutomationErrors.IdentityDelegation, "/identity"));
        (refused.Args["permission"], refused.Args["reason"]).ShouldBe(("commands.lockable.unlock", "not_held"));

        // Nobody known asks for it: refused, whatever the rights say.
        _h.Rights.Refusal = null;
        (await _h.Documents.ValidateAsync(Harness.Entry(_h.Document()), new Harness.View(null), Harness.Ct)).Lines().ShouldContain("aut.identity.not_delegable /identity");
    }

    [Fact]
    public async Task AUT_U_087_A_flow_that_can_send_a_critical_command_needs_a_proof_of_who_publishes_it()
    {
        JsonObject Mode(string mode) => _h.Document(d => Node(d, 0)["arguments"]!["mode"] = mode);

        (await _h.StepUpAsync(Mode("unlocked"))).ShouldBeFalse();
        (await _h.StepUpAsync(Mode("emergencyOpen"))).ShouldBeTrue();
        (await _h.StepUpAsync(Mode("{{vars.note}}"))).ShouldBeTrue("the variable can hold any mode");

        // Also where no device is yet, and for the device of the trigger.
        (await _h.StepUpAsync(_h.Document(d =>
        {
            Node(d, 0)["arguments"]!["mode"] = "lockedDown";
            Node(d, 0)["target"] = new JsonObject { ["selector"] = new JsonObject { ["locationsSubtree"] = new JsonArray(Guid.NewGuid().ToString()) } };
        }))).ShouldBeTrue();
        (await _h.StepUpAsync(_h.Document(d =>
        {
            Node(d, 0)["arguments"]!["mode"] = "lockedDown";
            Node(d, 0)["target"] = Json("""{"deviceId":"{{trigger.device}}"}""");
        }))).ShouldBeTrue();

        // The right itself asks for it.
        _h.Rights.Constraints[_h.DoorA2] = new GrantConstraints(RequireStepUp: true);
        (await _h.StepUpAsync(Mode("unlocked"))).ShouldBeTrue();
        (await _h.StepUpAsync(Off())).ShouldBeFalse("switched off it sends nothing");
        (await _h.Documents.RequiresStepUpAsync(Harness.Entry(null, EntryOperation.Delete), new Harness.View(_h.Alice), Harness.Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task AUT_U_088_A_command_a_second_person_must_approve_is_refused()
    {
        _h.Rights.Constraints[_h.DoorA2] = new GrantConstraints(RequireFourEyes: true);

        (await _h.ValidateAsync(_h.Document())).Lines().ShouldBe(["aut.command.approval_required /nodes/0/command"]);
        (await _h.ValidateAsync(_h.Document(d => Node(d, 0)["target"] = Json("""{"deviceId":"{{trigger.device}}"}""")))).Lines().ShouldBe(["aut.command.approval_required /nodes/0/command"]);
        (await _h.ValidateAsync(_h.Document(d => Node(d, 0)["target"]!["selector"]!["locationsSubtree"]![0] = "{{trigger.location}}"))).Lines()
            .ShouldBe(["aut.command.approval_required /nodes/0/command"], "a placeholder is no way around it");
        (await _h.ValidateAsync(_h.Document(d => Node(d, 0)["target"] = Json($$"""{"deviceId":"{{_h.DoorB.Value}}"}""")))).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_089_A_safety_automation_acts_for_an_identity_that_may_send_critical_commands()
    {
        var safety = _h.Document(d => d["safety"] = true);
        (await _h.ValidateAsync(safety)).ShouldBeEmpty();
        (await _h.StepUpAsync(safety)).ShouldBeTrue();

        // The identity needs the right, not the person: it still has it when the person has left.
        _h.Rights.Denied.Add((_h.Alice, "commands.priority.critical", null));
        (await _h.ValidateAsync(safety)).ShouldBeEmpty();
        _h.Rights.Denied.Add((_h.Robot, "commands.priority.critical", null));
        (await _h.ValidateAsync(safety)).Lines().ShouldBe(["aut.safety.not_allowed /safety"]);
        (await _h.ValidateAsync(_h.Document())).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_090_Switching_an_automation_off_needs_no_right_of_its_identity()
    {
        _h.Rights.Refusal = new DelegationRefusal(null, "administrator");
        _h.Rights.Denied.Add((_h.Robot, SetMode, null));
        _h.Users.Change(_h.Robot, u => u with { Enabled = false });

        (await _h.Documents.ValidateAsync(Harness.Entry(Off(d => d["safety"] = true)), new Harness.View(_h.Alice), Harness.Ct)).ShouldAllBe(p => p.Severity == ProblemSeverity.Warning);
        (await _h.Documents.ValidateAsync(Harness.Entry(_h.Document()), new Harness.View(_h.Alice), Harness.Ct)).ShouldContain(p => p.Severity == ProblemSeverity.Error);
    }

    [Fact]
    public async Task AUT_U_091_What_can_run_has_no_problem_also_one_that_is_started_by_hand()
    {
        var manual = JsonNode.Parse($$$"""
            { "key": "by-hand", "name": { "default": "By hand" }, "identity": "{{{_h.Robot.Value}}}", "trigger": { "kind": "manual" },
              "concurrency": { "policy": "queue" }, "nodes": [ { "id": "done", "type": "end" } ] }
            """)!.AsObject();
        (await _h.Documents.ValidateAsync(Harness.Entry(manual), new Harness.View(_h.Alice), Harness.Ct)).ShouldBeEmpty();
        (await _h.Documents.ValidateAsync(Harness.Entry(_h.Document()), new Harness.View(_h.Alice), Harness.Ct)).ShouldBeEmpty();
        (await _h.Documents.ValidateAsync(Harness.Entry(Off()), new Harness.View(_h.Alice), Harness.Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_092_A_key_belongs_to_one_automation()
    {
        await using var db = await DatabaseAsync();
        var first = Harness.Entry(_h.Document());
        (await ApplyAsync(db, [first])).ShouldBe([1L]);

        var second = Harness.Entry(_h.Document());
        (await _h.Documents.ValidateAsync(second, new Harness.View(_h.Alice, second), Harness.Ct)).Lines().ShouldContain("aut.key.duplicate /key");
        (await RefusalAsync(db, [second])).ShouldBe(AutomationErrors.KeyDuplicate);

        // Both in one draft, and an exchange.
        var other = Harness.Entry(_h.Document(d => d["key"] = "other"));
        var twin = Harness.Entry(_h.Document(d => d["key"] = "other"));
        (await _h.Documents.ValidateAsync(other, new Harness.View(_h.Alice, other, twin), Harness.Ct)).Lines().ShouldContain("aut.key.duplicate /key");
        (await RefusalAsync(db, [other, twin])).ShouldBe(AutomationErrors.KeyDuplicate);
        (await ApplyAsync(db, [other])).ShouldBe([1L]);
        DraftEntry[] exchange = [Harness.Entry(_h.Document(d => d["key"] = "other"), EntryOperation.Update, first.Ref.Id), Harness.Entry(_h.Document(), EntryOperation.Update, other.Ref.Id)];
        (await _h.Documents.ValidateAsync(exchange[0], new Harness.View(_h.Alice, exchange), Harness.Ct)).Lines().ShouldNotContain("aut.key.duplicate /key");
        (await ApplyAsync(db, exchange)).ShouldBe([2L, 2L]);
    }

    [Fact]
    public async Task AUT_U_093_A_publish_writes_versions_and_holds_the_calendars_until_it_is_done()
    {
        await using var db = await DatabaseAsync();
        var gated = _h.Document(d => d["trigger"]!["condition"] = "inSchedule('office-hours')");
        var create = Harness.Entry(gated);
        await using (var transaction = await db.BeginTransactionAsync(Harness.Ct))
        {
            var context = new ConfigApplyContext(_h.Alice, ChangeSetId.New(), 1, null) { Entries = [create] };
            (await _h.Applier.PrepareApplyAsync([create], db, transaction, context, Harness.Ct)).IsSuccess.ShouldBeTrue();
            _h.Calendars.Held.ShouldBe(["office-hours"]);
            await _h.Applier.AbortApplyAsync(context, Harness.Ct);
            _h.Calendars.Held.ShouldBeEmpty();
        }

        (await _h.Documents.LoadAsync("automations.automation", create.Ref.Id, Harness.Ct))!.Version.ShouldBe(1);
        (await ApplyAsync(db, [Harness.Entry(gated, EntryOperation.Update, create.Ref.Id)])).ShouldBe([2L]);
        (await _h.Uses.GetReferencesAsync(Harness.Ct)).ShouldHaveSingleItem().Calendar.ShouldBe("office-hours");
        (await RefusalAsync(db, [Harness.Entry(gated, EntryOperation.Create, create.Ref.Id)])).ShouldBe(ConfigurationErrors.EntryInvalid);
        (await RefusalAsync(db, [Harness.Entry(gated, EntryOperation.Update)])).ShouldBe(ConfigurationErrors.EntryInvalid);

        // The calendar goes in the same moment.
        _h.Calendars.Known.Clear();
        (await RefusalAsync(db, [Harness.Entry(gated, EntryOperation.Update, create.Ref.Id)])).ShouldBe("scheduling.calendar.not_found");
        (await ApplyAsync(db, [Harness.Entry(null, EntryOperation.Delete, create.Ref.Id)])).ShouldBe([0L]);
        _h.Store.Rows.ShouldBeEmpty();
        _h.Calendars.Held.ShouldBeEmpty();
    }

    private static async Task<SqliteConnection> DatabaseAsync()
    {
        var db = new SqliteConnection("DataSource=:memory:");
        await db.OpenAsync(Harness.Ct);
        return db;
    }

    private async Task<Kernel.Results.Result<IReadOnlyList<AppliedEntry>>> PublishAsync(SqliteConnection db, IReadOnlyList<DraftEntry> entries)
    {
        await using var transaction = await db.BeginTransactionAsync(Harness.Ct);
        var context = new ConfigApplyContext(_h.Alice, ChangeSetId.New(), 1, null) { Entries = entries };
        var result = await _h.Applier.PrepareApplyAsync(entries, db, transaction, context, Harness.Ct);
        if (result.TryGetValue(out var applied, out _))
        {
            await _h.Applier.CompleteApplyAsync(applied, context, Harness.Ct);
        }

        return result;
    }

    private async Task<IEnumerable<long>> ApplyAsync(SqliteConnection db, IReadOnlyList<DraftEntry> entries) => (await PublishAsync(db, entries)).Value.Select(a => a.NewVersion);

    private async Task<string> RefusalAsync(SqliteConnection db, IReadOnlyList<DraftEntry> entries) => (await PublishAsync(db, entries)).Error.Code.Value;
}
