using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Internal.Document;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>The document of an automation and the checks of its flow (spec AUT §4, §5).</summary>
public sealed class FlowTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private static JsonObject Node(JsonObject document, int index) => document["nodes"]![index]!.AsObject();

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private IEnumerable<string> Problems(Action<JsonObject> change) => _h.Compile(_h.Document(change)).Problems.Lines();

    [Fact]
    public void AUT_U_001_A_flow_is_read_and_ordered()
    {
        var compilation = _h.Compile(_h.Document());

        compilation.Problems.ShouldBeEmpty();
        var compiled = compilation.Compiled.ShouldNotBeNull();
        compiled.Graph.Start.ShouldBe("unlock");
        compiled.Graph.Next.ShouldBe(new Dictionary<(string, string), string> { [("unlock", "")] = "check", [("check", "then")] = "note", [("note", "")] = "failed" }, ignoreOrder: true);
        compiled.Expressions.Keys.ShouldBe(["/nodes/1/condition", "/nodes/2/value"], ignoreOrder: true);
        var automation = compiled.Automation;
        automation.Identity.ShouldBe(_h.Robot);
        automation.Location.ShouldBe(_h.BuildingA);
        automation.Name.Translations["fr"].ShouldBe("Porte forcée");
        automation.Trigger.ShouldBeOfType<Trigger.Event>().Kinds.Select(k => k.Value).ShouldBe(["doorPosition.forced", "doorPosition.heldOpen"]);
        automation.Steps[0].ShouldBeOfType<Step.Command>().ContinueOnFailure.ShouldBe(true);
    }

    [Fact]
    public void AUT_U_002_What_is_missing_misspelt_or_of_the_wrong_form_is_named_where_it_stands()
    {
        Problems(d => d.Remove("key")).ShouldBe(["common.value.required /key"]);
        Problems(d => d["key"] = "Door forced").ShouldBe(["common.value.invalid_format /key"]);
        Problems(d => d["enabeld"] = false).ShouldBe(["common.value.not_allowed /enabeld"]);
        Problems(d => d["safety"] = "yes").ShouldBe(["common.value.invalid_format /safety"]);
        Problems(d => d["identity"] = "robot").ShouldBe(["common.value.invalid_format /identity"]);
        Problems(d => d.Remove("concurrency")).ShouldBe(["common.value.required /concurrency"]);
        Problems(d => d["concurrency"]!["policy"] = "newest").ShouldBe(["common.value.not_allowed /concurrency/policy"]);
        Problems(d => d["failurePolicy"] = "retry").ShouldBe(["common.value.not_allowed /failurePolicy"]);
        Problems(d => d["variables"]![0]!["initial"] = "none").ShouldBe(["common.value.invalid_format /variables/0/initial"]);
        Problems(d => d["variables"]![1]!["name"] = "failures").ShouldBe(["common.value.duplicate /variables/1/name"]);
        Problems(d => Node(d, 1)["id"] = "unlock").ShouldBe(["common.value.duplicate /nodes/1/id"]);
        Problems(d => Node(d, 0)["timout"] = "PT5S").ShouldBe(["common.value.not_allowed /nodes/0/timout"]);
        Problems(d => Node(d, 0)["timeout"] = "15").ShouldBe(["common.value.invalid_format /nodes/0/timeout"]);
        Problems(d => Node(d, 0)["target"]!["selector"] = new JsonObject()).ShouldBe(["common.value.required /nodes/0/target/selector"]);
        Problems(d => Node(d, 0)["target"]!["selector"]!["locationsSubtree"]![0] = "here").ShouldBe(["common.value.invalid_format /nodes/0/target/selector/locationsSubtree/0"]);
        Problems(d => Node(d, 3)["message"] = "{{vars.note").ShouldBe(["common.value.invalid_format /nodes/3/message"]);
        Problems(d => d["trigger"]!["scope"] = new JsonObject()).ShouldBe(["aut.trigger.scope_empty /trigger/scope"]);
        _h.Compiler.Compile(Guid.NewGuid(), Harness.Element(JsonValue.Create("text")), _ => true).Problems.Lines().ShouldBe(["common.value.invalid_format "]);
    }

    [Fact]
    public void AUT_U_003_What_this_version_does_not_run_is_refused_and_told_apart_from_what_does_not_exist()
    {
        foreach (var kind in new[] { "schedule", "webhook", "called", "maintenance" })
        {
            Problems(d => d["trigger"] = Json($$"""{"kind":"{{kind}}"}""")).ShouldBe(["aut.block.not_available /trigger/kind"]);
        }

        foreach (var type in new[]
        {
            "raiseAlarm", "updateAlarm", "closeAlarm", "comment", "notify", "showOnScreens", "setVirtual", "startAutomation", "callScript", "http", "bookmark", "snapshot", "askOperator",
        })
        {
            Problems(d => d["nodes"]!.AsArray().Add(Json($$"""{"id":"extra","type":"{{type}}"}"""))).ShouldBe(["aut.block.not_available /nodes/4/type"], type);
        }

        Problems(d => d["trigger"]!["kind"] = "evnt").ShouldBe(["common.value.not_allowed /trigger/kind"]);
        Problems(d => Node(d, 0)["type"] = "comand").ShouldBe(["common.value.not_allowed /nodes/0/type"]);
    }

    [Fact]
    public void AUT_U_127_Steps_that_hold_others_are_checked_as_the_flow_around_them()
    {
        // In place of the last step, after "note"; "unlock" and "check" come before it, "note" too.
        IEnumerable<string> Holds(string step) => Problems(d => Node(d, 3).ReplaceWith(Json(step)));
        const string End = """{"id":"done","type":"end"}""";
        Holds($$$"""{"id":"failed","type":"repeat","count":2,"body":{"nodes":[{{{End}}}]}}""").ShouldBeEmpty();
        Holds("""{"id":"failed","type":"repeat","count":101,"body":{"nodes":[]}}""").ShouldBe(["common.value.out_of_range /nodes/3/count"]);
        Holds("""{"id":"failed","type":"repeat","count":1,"body":{"nodes":[]}}""").ShouldBe(["aut.flow.empty /nodes/3/body/nodes"]);
        Holds("""{"id":"failed","type":"repeat"}""").ShouldBe(["common.value.required /nodes/3/body", "common.value.required /nodes/3/count"]);
        Holds("""{"id":"failed","type":"parallel","join":"some","branches":[]}""").ShouldBe(["common.value.not_allowed /nodes/3/join", "common.value.required /nodes/3/branches"]);
        Holds("""{"id":"failed","type":"wait","duration":"PT10M"}""").ShouldBe(["common.value.out_of_range /nodes/3/duration"], "a run of ten minutes cannot wait as long");
        Holds("""{"id":"failed","type":"waitUntil","condition":"steps.nothing.total > 1"}""").ShouldBe(["common.value.required /nodes/3/timeout"]);

        // Ids are unique in all of it, a way back or out of a flow does not exist, and a step sees what came before the one that holds it.
        Holds("""{"id":"failed","type":"try","body":{"nodes":[{"id":"unlock","type":"end"}]}}""").ShouldBe(["common.value.duplicate /nodes/3/body/nodes/0/id"]);
        Holds("""{"id":"failed","type":"try","body":{"nodes":[{"id":"a","type":"if","condition":"true"}],"edges":[{"from":"a","to":"unlock","branch":"then"}]}}""")
            .ShouldBe(["aut.flow.step_unknown /nodes/3/body/edges/0/to"]);
        Holds("""{"id":"failed","type":"try","body":{"nodes":[{"id":"a","type":"if","condition":"steps.unlock.failed > 0"}]}}""").ShouldBeEmpty();
        const string Command = """{"id":"open","type":"command","target":{"deviceId":"{{trigger.device}}"},"command":"doorMode.setMode","arguments":{"mode":"unlocked"}}""";
        Holds($$$"""{"id":"failed","type":"parallel","join":"all","branches":[{"name":"a","nodes":[{{{Command}}}]},{"name":"b","nodes":[{"id":"x","type":"if","condition":"steps.open.failed > 0"}]}]}""")
            .ShouldBe(["aut.expression.invalid /nodes/3/branches/1/nodes/0/condition"], "what runs at the same time is not known");
        Problems(d =>
        {
            Node(d, 3).ReplaceWith(Json($$$"""{"id":"failed","type":"try","body":{"nodes":[{{{Command}}}]}}"""));
            d["nodes"]!.AsArray().Add(Json("""{"id":"last","type":"end","message":"{{steps.open.failed}}"}"""));
            d["edges"]!.AsArray().Add(Json("""{"from":"failed","to":"last","branch":"failed"}"""));
        }).ShouldBeEmpty();

        var deep = End;
        for (var i = 1; i <= 6; i++)
        {
            deep = $$$"""{"id":"{{{(i == 6 ? "failed" : "t" + i)}}}","type":"try","body":{"nodes":[{{{deep}}}]}}""";
        }

        Holds(deep).ShouldBe(["aut.flow.too_deep /nodes/3/body/nodes/0/body/nodes/0/body/nodes/0/body/nodes/0/body/nodes/0/body"]);
    }

    [Fact]
    public void AUT_U_004_A_flow_has_one_first_step_one_next_step_per_outcome_and_no_way_back()
    {
        static JsonArray Edges(JsonObject d) => d["edges"]!.AsArray();

        Problems(d => { d["nodes"] = new JsonArray(); d["edges"] = new JsonArray(); }).ShouldBe(["aut.flow.empty /nodes"]);
        Problems(d => Edges(d).RemoveAt(2)).ShouldBe(["aut.flow.start_unclear /edges"]);
        Problems(d => Edges(d).Add(Json("""{"from":"note","to":"unlock"}"""))).ShouldBe(["aut.flow.branch_twice /edges/3"]);
        Problems(d => Edges(d)[2]!["to"] = "unlock").ShouldBe(["aut.flow.cycle /edges"]);
        Problems(d => Edges(d)[2]!["to"] = "nowhere").ShouldBe(["aut.flow.step_unknown /edges/2/to"]);
        Problems(d => Edges(d)[1]!["branch"] = "yes").ShouldBe(["aut.flow.branch_unknown /edges/1"]);
        Problems(d => Edges(d)[1]!.AsObject().Remove("branch")).ShouldBe(["aut.flow.branch_unknown /edges/1"]);
        Problems(d => Edges(d)[0]!["branch"] = "then").ShouldBe(["aut.flow.branch_unknown /edges/0"]);
        Problems(d => Edges(d).Add(Json("""{"from":"failed","to":"unlock"}"""))).ShouldBe(["aut.flow.branch_unknown /edges/3"]);

        // Two ways may meet again.
        Problems(d => Edges(d).Add(Json("""{"from":"check","to":"failed","branch":"else"}"""))).ShouldBeEmpty();
    }

    [Fact]
    public void AUT_U_005_Limits_have_safe_defaults_and_bounds()
    {
        var limits = _h.Compile(_h.Document(d => d.Remove("limits"))).Automation!.Limits;
        limits.ShouldBe(new Limits(TimeSpan.FromHours(1), 500, TimeSpan.FromSeconds(60), 60));

        Problems(d => d["limits"]!["maxStartAge"] = "PT15M").ShouldBeEmpty();
        Problems(d => d["limits"]!["maxStartAge"] = "PT15M1S").ShouldBe(["common.value.out_of_range /limits/maxStartAge"]);
        Problems(d => d["limits"]!["maxStartAge"] = "PT0S").ShouldBe(["common.value.out_of_range /limits/maxStartAge"]);
        Problems(d => d["limits"]!["maxSteps"] = 0).ShouldBe(["common.value.out_of_range /limits/maxSteps"]);
        Problems(d => d["limits"]!["maxStartsPerMinute"] = 601).ShouldBe(["common.value.out_of_range /limits/maxStartsPerMinute"]);
    }

    [Fact]
    public void AUT_U_011_A_trigger_names_events_and_commands_its_devices_have()
    {
        Problems(d => d["trigger"]!["events"]![1] = "doorPosition.melted").ShouldBe(["aut.trigger.event_unknown /trigger/events/1"]);
        Problems(d => d["trigger"]!["scope"] = Json("""{"types":["intrusion.zone"]}""")).ShouldBe(["aut.trigger.event_unknown /trigger/events/0", "aut.trigger.event_unknown /trigger/events/1"]);
        Problems(d => d["trigger"] = Json("""{"kind":"commandResult","commands":["doorMode.setMode"],"outcomes":["failed","timedOut"]}""")).ShouldBeEmpty();
        Problems(d => d["trigger"] = Json("""{"kind":"commandResult","commands":["doorMode.paint"],"outcomes":["failed"]}""")).ShouldBe(["aut.command.unsupported /trigger/commands/0"]);
        Problems(d => d["trigger"] = Json("""{"kind":"commandResult","commands":["doorMode.setMode"],"outcomes":["queued"]}""")).ShouldBe(["common.value.not_allowed /trigger/outcomes/0"]);
        Problems(d => d["trigger"] = Json("""{"kind":"alarm","transitions":["raised"],"minPriority":800,"maxPriority":100}""")).ShouldBe(["common.value.out_of_range /trigger/maxPriority"]);
        Problems(d => d["trigger"] = Json("""{"kind":"alarm","transitions":["raised","escalated"],"minPriority":800,"condition":"trigger.transition == 'raised' && trigger.priority > 900"}""")).ShouldBeEmpty();
    }

    [Fact]
    public void AUT_U_012_A_command_goes_to_devices_that_have_it_with_arguments_it_takes()
    {
        Problems(d => Node(d, 0)["command"] = "armable.disarm").ShouldBe(["aut.command.unsupported /nodes/0/command"]);
        Problems(d => Node(d, 0)["arguments"]!["mode"] = "ajar").ShouldBe(["model.value.enum_unknown /nodes/0/arguments/mode"]);
        Problems(d => Node(d, 0)["arguments"] = new JsonObject()).ShouldBe(["common.value.required /nodes/0/arguments/mode"]);
        Problems(d => Node(d, 0)["target"] = Json($$"""{"deviceId":"{{_h.DoorB.Value}}"}""")).ShouldBeEmpty();
        Problems(d => Node(d, 0)["target"] = Json($$"""{"deviceId":"{{_h.ZoneB.Value}}"}""")).ShouldBe(["aut.command.unsupported /nodes/0/command"]);
        Problems(d => Node(d, 0)["target"] = Json($$"""{"deviceId":"{{Guid.NewGuid()}}"}""")).ShouldBe(["aut.target.not_published /nodes/0/target/deviceId"]);
        Problems(d => Node(d, 0)["outputs"] = Json("""{"failed":"missing"}""")).ShouldBe(["aut.variable.unknown /nodes/0/outputs/failed"]);
        Problems(d => Node(d, 0)["outputs"] = Json("""{"failed":"note"}""")).ShouldBe(["aut.expression.type /nodes/0/outputs/failed"]);
    }

    [Fact]
    public void AUT_U_023_Expressions_know_the_trigger_the_variables_and_the_steps_before()
    {
        Problems(d => Node(d, 1)["condition"] = "vars.failure > 0").ShouldBe(["aut.expression.invalid /nodes/1/condition"]);
        Problems(d => Node(d, 1)["condition"] = "trigger.payload.openFor == null").ShouldBeEmpty();
        Problems(d => Node(d, 1)["condition"] = "trigger.payload.badge == null").ShouldBe(["aut.expression.invalid /nodes/1/condition"]);
        Problems(d => Node(d, 1)["condition"] = "trigger.deviceName").ShouldBe(["aut.expression.invalid /nodes/1/condition"]);
        Problems(d => Node(d, 1)["condition"] = "event.kind == 'x'").ShouldBe(["aut.placeholder.unknown /nodes/1/condition"]);
        Problems(d => Node(d, 1)["condition"] = "device.doorPosition.position == 'open'").ShouldBeEmpty();
        Problems(d => Node(d, 1)["condition"] = "device.zoneInput.state == 'open'").ShouldBe(["aut.expression.invalid /nodes/1/condition"]);
        Problems(d => Node(d, 2)["value"] = "vars.failures + 1").ShouldBe(["aut.expression.type /nodes/2/value"]);
        Problems(d => Node(d, 2)["variable"] = "nota").ShouldBe(["aut.variable.unknown /nodes/2/variable"]);

        // A step that cannot have run before: the command of the other branch.
        Problems(d =>
        {
            d["nodes"]!.AsArray().Add(Json($$$"""{"id":"other","type":"command","target":{"deviceId":"{{{_h.DoorB.Value}}}"},"command":"doorMode.setMode","arguments":{"mode":"normal"}}"""));
            d["edges"]!.AsArray().Add(Json("""{"from":"check","to":"other","branch":"else"}"""));
            Node(d, 2)["value"] = "string(steps.other.failed)";
        }).ShouldBe(["aut.expression.invalid /nodes/2/value"]);

        // Started by hand there is no device, only what the person gave.
        JsonObject Manual(string condition) => _h.Document(d =>
        {
            d["trigger"] = Json("""{"kind":"manual","parameters":[{"name":"level","type":"int","required":true}]}""");
            d["concurrency"]!.AsObject().Remove("key");
            Node(d, 1)["condition"] = condition;
            Node(d, 2)["value"] = "'x'";
        });
        _h.Compile(Manual("trigger.parameters.level > 2")).Problems.ShouldBeEmpty();
        _h.Compile(Manual("trigger.parameters.levle > 2")).Problems.Lines().ShouldBe(["aut.expression.invalid /nodes/1/condition"]);
        _h.Compile(Manual("device.name == 'x'")).Problems.Lines().ShouldBe(["aut.placeholder.unknown /nodes/1/condition"]);
    }

    [Fact]
    public void AUT_U_024_Placeholders_name_something_of_the_right_type()
    {
        Problems(d => d["concurrency"]!["key"] = "{{vars.note}}").ShouldBe(["aut.placeholder.unknown /concurrency/key"]);
        Problems(d => Node(d, 3)["message"] = "{{trigger.payload}}").ShouldBe(["aut.placeholder.unknown /nodes/3/message"]);
        Problems(d => Node(d, 0)["target"] = Json("""{"deviceId":"{{trigger.device}}"}""")).ShouldBeEmpty();
        Problems(d => Node(d, 0)["target"] = Json("""{"deviceId":"{{vars.failures}}"}""")).ShouldBe(["aut.expression.type /nodes/0/target/deviceId"]);
        Problems(d => Node(d, 0)["target"]!["selector"]!["locationsSubtree"]![0] = "{{trigger.location}}").ShouldBeEmpty();
        Problems(d => Node(d, 0)["target"]!["selector"]!["locationsSubtree"]![0] = "{{trigger.place}}").ShouldBe(["aut.placeholder.unknown /nodes/0/target/selector/locationsSubtree/0"]);
        Problems(d => Node(d, 0)["arguments"]!["mode"] = "{{vars.note}}").ShouldBeEmpty("which mode is known in a run only");
        Problems(d => Node(d, 0)["arguments"]!["mode"] = "{{vars.failures}}").ShouldBe(["aut.expression.type /nodes/0/arguments/mode"]);
        Problems(d => Node(d, 0)["arguments"]!["until"] = "{{trigger.time}}").ShouldBeEmpty();
        Problems(d => d["trigger"]!["scope"]!["locationsSubtree"]![0] = "{{trigger.location}}").ShouldBe(["common.value.invalid_format /trigger/scope/locationsSubtree/0"]);
    }

    [Fact]
    public void AUT_U_025_A_switch_compares_values_of_one_kind()
    {
        JsonObject Switch(string value, string cases) => _h.Document(d =>
        {
            d["nodes"]!.AsArray()[1] = Json($$"""{"id":"check","type":"switch","value":"{{value}}","cases":{{cases}}}""");
        });

        _h.Compile(Switch("vars.failures", """[{"branch":"then","equals":0},{"branch":"many","equals":3}]""")).Problems.ShouldBeEmpty();
        _h.Compile(Switch("vars.failures", """[{"branch":"then","equals":"none"}]""")).Problems.Lines().ShouldBe(["aut.expression.type /nodes/1/cases/0/equals"]);
        _h.Compile(Switch("device.doorPosition.position", """[{"branch":"then","equals":"opne"}]""")).Problems.Lines().ShouldBe(["common.value.not_allowed /nodes/1/cases/0/equals"]);
        _h.Compile(Switch("vars.failures", """[{"branch":"then","equals":0},{"branch":"default","equals":3}]""")).Problems.Lines().ShouldBe(["common.value.duplicate /nodes/1/cases/1/branch"]);
    }

    [Fact]
    public void AUT_U_086_The_calendars_of_a_flow_exist_and_are_reported_as_used()
    {
        var known = _h.Document(d => d["trigger"]!["condition"] = "inSchedule('office-hours')");
        _h.Compile(known).Problems.ShouldBeEmpty();
        Problems(d => Node(d, 1)["condition"] = "inSchedule('nights')").ShouldBe(["aut.calendar.unknown /nodes/1/condition"]);

        var entry = Harness.Entry(known);
        var use = _h.Uses.ReferencesIn(entry).ShouldHaveSingleItem();
        (use.Calendar, use.Kind, use.Id, use.Name).ShouldBe(("office-hours", "automations.automation", entry.Ref.Id, "Door forced"));
        _h.Uses.ReferencesIn(Harness.Entry(_h.Document())).ShouldBeEmpty();
        _h.Uses.ReferencesIn(Harness.Entry(Json("""{"key":"broken"}"""))).ShouldBeEmpty();
    }
}
