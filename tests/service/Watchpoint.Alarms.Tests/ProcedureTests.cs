using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Procedures;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Procedures: validation, branching, mandatory steps, versions, answers, step kinds, CRUD (spec ALM §12, ALM-U-086…093, ALM-U-098).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class ProcedureTests : AlarmRig
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static ProcedureStep Step(string id, ProcedureStepKind kind, string? parameters = null, bool mandatory = true, params Branch[] branches) =>
        new(id, kind, LocalizedName.Of(id), mandatory, parameters is null ? null : Json(parameters), branches.Length == 0 ? null : branches);

    private static readonly ProcedureStep[] _allKinds =
    [
        Step("read", ProcedureStepKind.Instruction),
        Step("check", ProcedureStepKind.Checklist, """{ "items": ["lights", "door"] }"""),
        Step("ask", ProcedureStepKind.Question, """{ "choices": [{ "value": "yes", "label": "Yes" }, { "value": "no", "label": "No" }] }"""),
        Step("count", ProcedureStepKind.Input, """{ "type": "number" }"""),
        Step("note", ProcedureStepKind.Input, """{ "type": "text" }"""),
        Step("phone", ProcedureStepKind.Call, """{ "contactSource": "location" }"""),
        Step("open", ProcedureStepKind.Action, """{ "command": { "path": "doorControl.unlock", "arguments": {} } }"""),
        Step("pause", ProcedureStepKind.Wait, """{ "duration": "PT30S" }"""),
    ];

    private async Task<Procedure> Create(params ProcedureStep[] steps)
    {
        var saved = await _procedures.SaveAsync(new Procedure(default, LocalizedName.Of("Forced door"), steps, 0), create: true, TestContext.Current.CancellationToken);
        return saved.TryGetValue(out var p, out var e) ? p : throw new ShouldAssertException(e!.Code.Value + " " + string.Join(";", e.FieldErrors.Select(f => f.Path + " " + f.Code.Value)));
    }

    private AlarmRule RuleWith(Procedure procedure, LifecyclePolicy? policy = null)
    {
        _h.Environment.Procedures.Add(procedure.Id);
        return Use(Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Manual()), key: "proc." + Guid.NewGuid().ToString("N")[..8]) with
        {
            Procedure = procedure.Id,
            Lifecycle = policy ?? new LifecyclePolicy(),
        });
    }

    private AlarmLifecycle Life(Alarm alarm) => _runtime.Partition(alarm.Partition);

    private string Answer(Alarm alarm, string step, string value)
    {
        var result = Life(alarm).AnswerProcedureStep(alarm.Id, _op, step, new ProcedureAnswer(value), _t0.AddSeconds(5));
        if (result.TryGetValue(out var transitions, out var error))
        {
            _runtime.Publish(Emitter(alarm.Source.Device!.Value, 5), transitions);
            return "ok";
        }

        return error!.Code.Value;
    }

    private static IReadOnlyList<string> Codes(IReadOnlyList<FieldError> errors) => [.. errors.Select(e => e.Code.Value + " " + e.Path)];

    [Fact]
    public async Task ALM_U_086_Answers_are_validated_by_step_kind()
    {
        var procedure = await Create(_allKinds);
        var alarm = Raise(RuleWith(procedure), Ids.D1);

        Answer(alarm, "read", "ok").ShouldBe(AlarmErrors.ProcedureAnswerInvalid);
        Answer(alarm, "read", "done").ShouldBe("ok");
        Answer(alarm, "check", "0").ShouldBe(AlarmErrors.ProcedureAnswerInvalid);         // every item must be ticked
        Answer(alarm, "check", "1,0").ShouldBe("ok");
        Answer(alarm, "ask", "maybe").ShouldBe(AlarmErrors.ProcedureAnswerInvalid);
        Answer(alarm, "ask", "no").ShouldBe("ok");
        Answer(alarm, "count", "three").ShouldBe(AlarmErrors.ProcedureAnswerInvalid);
        Answer(alarm, "count", "3.5").ShouldBe("ok");
        Answer(alarm, "note", "  ").ShouldBe(AlarmErrors.ProcedureAnswerInvalid);
        Answer(alarm, "note", new string('x', 2001)).ShouldBe(AlarmErrors.ProcedureAnswerInvalid);
        Answer(alarm, "note", "glass broken").ShouldBe("ok");
        Answer(alarm, "phone", "busy").ShouldBe(AlarmErrors.ProcedureAnswerInvalid);
        Answer(alarm, "phone", "called").ShouldBe("ok");
        Answer(alarm, "nope", "done").ShouldBe(AlarmErrors.ProcedureStepUnknown);

        // Parameters are validated by kind when the procedure is saved.
        Codes(ProcedureRules.Validate(new Procedure(default, LocalizedName.Of("p"),
        [
            Step("a", ProcedureStepKind.Checklist, """{ "items": [] }"""),
            Step("b", ProcedureStepKind.Question, """{ "choices": [{ "value": "yes", "label": "Yes" }] }"""),
            Step("c", ProcedureStepKind.Input, """{ "type": "date" }"""),
            Step("d", ProcedureStepKind.Call, """{ "contactSource": "fixed" }"""),
            Step("e", ProcedureStepKind.Instruction, "[1]"),
        ], 0))).ShouldBe(
        [
            "alarms.procedure.parameters_invalid /steps/0/parameters", "alarms.procedure.parameters_invalid /steps/1/parameters",
            "alarms.procedure.parameters_invalid /steps/2/parameters", "alarms.procedure.parameters_invalid /steps/3/parameters",
            "alarms.procedure.parameters_invalid /steps/4/parameters",
        ]);
    }

    private static readonly ProcedureStep[] _branching =
    [
        Step("intruder", ProcedureStepKind.Question, """{ "choices": [{ "value": "yes", "label": "Yes" }, { "value": "no", "label": "No" }] }""", true,
            new Branch("no", "report")),
        Step("police", ProcedureStepKind.Call, """{ "contactSource": "fixed", "phone": "112" }"""),
        Step("guard", ProcedureStepKind.Instruction),
        Step("report", ProcedureStepKind.Input, """{ "type": "text" }"""),
        Step("photo", ProcedureStepKind.Input, """{ "type": "photo" }""", mandatory: false),
    ];

    [Fact]
    public async Task ALM_U_087_Branching_jumps_over_steps()
    {
        var procedure = await Create(_branching);
        string[] Reachable(params (string Step, string Value)[] answers) =>
            [.. ProcedureRules.Reachable(procedure, answers.ToDictionary(a => a.Step, a => new ProcedureAnswer(a.Value))).Select(s => s.Id)];

        Reachable().ShouldBe(["intruder", "police", "guard", "report", "photo"]);
        Reachable(("intruder", "yes")).ShouldBe(["intruder", "police", "guard", "report", "photo"]);
        Reachable(("intruder", "no")).ShouldBe(["intruder", "report", "photo"]);
    }

    [Fact]
    public async Task ALM_U_088_Mandatory_reachable_steps_block_close_and_branched_out_steps_do_not()
    {
        var procedure = await Create(_branching);
        var rule = RuleWith(procedure);
        var alarm = Raise(rule, Ids.D1);
        _runtime.Publish(Emitter(Ids.D1, 1), Life(alarm).Acknowledge(alarm.Id, _op, _t0.AddSeconds(1)).Value);
        _runtime.Handle(Emitter(Ids.D1, 2), [new AlarmRequest.Resolve(rule.Id, Ids.D1, _t0.AddSeconds(2), false)]);
        Current(alarm.Id).State.ShouldBe(AlarmState.Resolved);       // not auto-closed: the procedure is not done

        var refused = Life(alarm).Close(alarm.Id, _op, null, _t0.AddSeconds(3));
        refused.TryGetValue(out _, out var error).ShouldBeFalse();
        error!.Code.Value.ShouldBe(AlarmErrors.ProcedureIncomplete);
        error.Args["steps"].ShouldBe("intruder,police,guard,report");

        Answer(alarm, "intruder", "no").ShouldBe("ok");               // police and guard are skipped now
        Life(alarm).Close(alarm.Id, _op, null, _t0.AddSeconds(4)).TryGetValue(out _, out error).ShouldBeFalse();
        error!.Args["steps"].ShouldBe("report");
        Answer(alarm, "report", "false alarm, cat").ShouldBe("ok");  // the optional photo is not needed
        Life(alarm).Close(alarm.Id, _op, null, _t0.AddSeconds(6)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_U_089_The_alarm_keeps_the_procedure_version_it_was_raised_with()
    {
        var v1 = await Create(Step("read", ProcedureStepKind.Instruction));
        var rule = RuleWith(v1);
        var first = Raise(rule, Ids.D1);
        var v2 = (await _procedures.SaveAsync(v1 with { Steps = [Step("read", ProcedureStepKind.Instruction), Step("call", ProcedureStepKind.Call, """{ "contactSource": "location" }""")] },
            create: false, TestContext.Current.CancellationToken)).Value;
        var second = Raise(rule, Ids.D2);

        v2.Version.ShouldBe(2);
        first.Procedure.ShouldBe(v1.Id);
        first.ProcedureVersion.ShouldBe(1);
        second.ProcedureVersion.ShouldBe(2);
        Life(first).ProcedureOf(first)!.Steps.Count.ShouldBe(1);
        Life(second).ProcedureOf(second)!.Steps.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ALM_U_090_Answers_are_recorded_in_the_timeline()
    {
        var procedure = await Create(_branching);
        var alarm = Raise(RuleWith(procedure), Ids.D1);
        _partitions.Records.Clear();

        Life(alarm).AnswerProcedureStep(alarm.Id, _op, "intruder", new ProcedureAnswer("no", FalseAlarm: true), _t0.AddSeconds(5)).TryGetValue(out var ts, out _).ShouldBeTrue();
        _runtime.Publish(Emitter(Ids.D1, 5), ts!);

        var record = _partitions.Records.ShouldHaveSingleItem();
        record.Kind.ShouldBe("alarm.procedureAnswered");
        var body = new LogRecord(1, record).BodyAs<AlarmTransitionBody>(_runtime.Registry);
        body.Detail!.Value.GetProperty("step").GetString().ShouldBe("intruder");
        body.Detail.Value.GetProperty("answer").GetString().ShouldBe("no");
        body.Detail.Value.GetProperty("falseAlarm").GetBoolean().ShouldBeTrue();
        body.FalseAlarm.ShouldBe(true);
        body.Actor!.User.ShouldBe(_op.User!.Value.Value);
        Current(alarm.Id).ProcedureAnswers["intruder"].ShouldBe(new ProcedureAnswer("no", true));
    }

    [Fact]
    public async Task ALM_U_091_Action_step_is_answered_with_the_command_the_operator_sent()
    {
        var procedure = await Create(Step("open", ProcedureStepKind.Action, """{ "command": { "path": "doorControl.unlock", "arguments": { "seconds": 5 } } }"""));
        var alarm = Raise(RuleWith(procedure), Ids.D1);

        // The UI sends the command through CMD with the operator's identity (CMD checks their rights) and answers with the accepted command id.
        Answer(alarm, "open", "run").ShouldBe(AlarmErrors.ProcedureAnswerInvalid);
        var command = Guid.NewGuid().ToString();
        Answer(alarm, "open", command).ShouldBe("ok");
        Current(alarm.Id).ProcedureAnswers["open"].Value.ShouldBe(command);

        Codes(ProcedureRules.Validate(new Procedure(default, LocalizedName.Of("p"),
        [
            Step("a", ProcedureStepKind.Action, """{ "command": { "arguments": {} } }"""),
            Step("b", ProcedureStepKind.Action, """{ "command": { "path": "x.y" }, "automation": "auto-1" }"""),
            Step("c", ProcedureStepKind.Action, """{ "automation": "auto-1" }"""),
        ], 0))).ShouldBe(["alarms.procedure.parameters_invalid /steps/0/parameters", "alarms.procedure.parameters_invalid /steps/1/parameters"]);
    }

    [Fact]
    public async Task ALM_U_092_Wait_step_carries_its_duration()
    {
        var procedure = await Create(Step("pause", ProcedureStepKind.Wait, """{ "duration": "PT2M" }"""));
        var alarm = Raise(RuleWith(procedure), Ids.D1);

        ProcedureRules.WaitDuration(procedure.Steps[0]).ShouldBe(TimeSpan.FromMinutes(2));
        var dto = ProcedureDto.For(procedure, alarm, null);
        dto.Steps[0].Kind.ShouldBe("wait");
        dto.Steps[0].Parameters!.Value.GetProperty("duration").GetString().ShouldBe("PT2M");
        Answer(alarm, "pause", "done").ShouldBe(AlarmErrors.ProcedureAnswerInvalid);
        Answer(alarm, "pause", "waited").ShouldBe("ok");

        Codes(ProcedureRules.Validate(new Procedure(default, LocalizedName.Of("p"),
        [
            Step("a", ProcedureStepKind.Wait, """{ "duration": "PT25H" }"""),
            Step("b", ProcedureStepKind.Wait, """{ "duration": "soon" }"""),
            Step("c", ProcedureStepKind.Wait, """{ "duration": "PT0S" }"""),
        ], 0))).Count.ShouldBe(3);
    }

    private sealed class Contacts(LocationContact? contact) : IAlarmContactDirectory
    {
        public List<DeviceId> Asked { get; } = [];

        public LocationContact? ForDevice(DeviceId device)
        {
            Asked.Add(device);
            return contact;
        }
    }

    [Fact]
    public async Task ALM_U_093_Call_step_contact_is_resolved_from_the_location()
    {
        var procedure = await Create(
            Step("call", ProcedureStepKind.Call, """{ "contactSource": "location" }"""),
            Step("fixed", ProcedureStepKind.Call, """{ "contactSource": "fixed", "phone": "112" }"""));
        var alarm = Raise(RuleWith(procedure), Ids.D1);
        var contacts = new Contacts(new LocationContact(Ids.Floor.Value, "Floor 1", "1 Main St", "+33 1 23 45 67 89"));

        var dto = ProcedureDto.For(procedure, alarm, contacts);

        contacts.Asked.ShouldBe([Ids.D1]);
        var parameters = dto.Steps[0].Parameters!.Value;
        parameters.GetProperty("phone").GetString().ShouldBe("+33 1 23 45 67 89");
        parameters.GetProperty("contact").GetProperty("name").GetString().ShouldBe("Floor 1");
        parameters.GetProperty("contact").GetProperty("locationId").GetString().ShouldBe(Ids.Floor.Value.ToString());
        dto.Steps[1].Parameters!.Value.TryGetProperty("contact", out _).ShouldBeFalse();

        // The view is the UI contract: camelCase members and kinds.
        var json = JsonSerializer.SerializeToElement(dto, ApiJson.Options);
        json.GetProperty("version").GetInt64().ShouldBe(1);
        json.GetProperty("steps")[0].GetProperty("kind").GetString().ShouldBe("call");
        json.GetProperty("steps")[0].GetProperty("mandatory").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_U_098_Procedure_CRUD_validation()
    {
        var ct = TestContext.Current.CancellationToken;
        var invalid = await _procedures.SaveAsync(new Procedure(default, LocalizedName.Of("p"),
        [
            Step("Start", ProcedureStepKind.Instruction),
            Step("ask", ProcedureStepKind.Question, """{ "choices": [{ "value": "a", "label": "A" }, { "value": "b", "label": "B" }] }""", true,
                new Branch("a", "ghost"), new Branch("b", "ask")),
            Step("ask", ProcedureStepKind.Instruction),
        ], 0), create: true, ct);
        invalid.TryGetValue(out _, out var error).ShouldBeFalse();
        error!.Code.Value.ShouldBe(AlarmErrors.ProcedureInvalid);
        Codes(error.FieldErrors).ShouldBe(
        [
            "alarms.procedure.step_id_invalid /steps/0/id", "alarms.procedure.step_id_duplicate /steps/2/id",
            "alarms.procedure.branch_unknown /steps/1/branches/0/gotoStepId", "alarms.procedure.branch_cycle /steps/1/branches/1/gotoStepId",
        ], ignoreOrder: true);
        (await _procedures.SaveAsync(new Procedure(default, LocalizedName.Of("p"), [], 0), create: true, ct)).Error!.FieldErrors.Single().Code.Value.ShouldBe(AlarmErrors.ProcedureStepsRange);

        var created = await Create(Step("read", ProcedureStepKind.Instruction));
        created.Version.ShouldBe(1);
        (await _procedures.SaveAsync(created with { Id = ProcedureId.New() }, create: false, ct)).Error!.Code.Value.ShouldBe(AlarmErrors.ProcedureNotFound);

        // In use by a rule: refused; unused: deleted, its versions kept for the alarms.
        (await _procedures.DeleteAsync(created.Id, _ => ["door.forced"], ct)).Error!.Code.Value.ShouldBe(AlarmErrors.ProcedureInUse);
        (await _procedures.DeleteAsync(created.Id, _ => [], ct)).IsSuccess.ShouldBeTrue();
        _procedures.Current(created.Id).ShouldBeNull();
        _procedures.Version(created.Id, 1).ShouldNotBeNull();
        _procedures.List().ShouldBeEmpty();

        // Stored versions load back.
        var store = new Watchpoint.Alarms.Internal.Storage.InMemoryProcedureStore();
        var service = new ProcedureService(store);
        var p = (await service.SaveAsync(new Procedure(default, LocalizedName.Of("again"), [Step("read", ProcedureStepKind.Instruction)], 0), true, ct)).Value;
        await service.SaveAsync(p, false, ct);
        var reloaded = new ProcedureService(store);
        await reloaded.LoadAsync(ct);
        reloaded.Current(p.Id)!.Version.ShouldBe(2);
        reloaded.Version(p.Id, 1).ShouldNotBeNull();
    }
}
