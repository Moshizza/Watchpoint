using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>The rules of a run, step by step (spec AUT §7).</summary>
public sealed class RunLogicTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private static JsonObject Node(JsonObject document, int index) => document["nodes"]![index]!.AsObject();

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private CompiledAutomation Compile(Action<JsonObject>? change = null)
    {
        var compilation = _h.Compile(_h.Document(change ?? (_ => { })));
        compilation.Problems.Lines().ShouldBeEmpty();
        return compilation.Compiled!;
    }

    private RunState Start(CompiledAutomation compiled) => new(AutomationRunId.New(), compiled.Automation.Id, 1, [], _h.Time.GetUtcNow(),
        new Dictionary<string, WpValue>
        {
            ["device"] = WpValue.String(_h.DoorA1.Value.ToString()),
            ["deviceName"] = WpValue.String("Front door"),
            ["location"] = WpValue.String(_h.BuildingA.Value.ToString()),
            ["time"] = WpValue.Timestamp(_h.Time.GetUtcNow()),
        },
        compiled.Automation.Variables.ToDictionary(v => v.Name, v => v.Initial), new Dictionary<string, WpValue>(), compiled.Graph.Start);

    private FlowContext Context(RunState run) => new(_h.Time.GetUtcNow(), SiteTimeZone.FromIana("UTC").Value, RunLogic.Objects(run), (_, _) => false);

    /// <summary>Runs to the end, sends commands to a fake that answers, and writes down what happened.</summary>
    private (RunState End, List<string> Steps, List<CommandRequest> Sent) Run(CompiledAutomation compiled, Func<CommandRequest, StepResult> send, RunState? from = null)
    {
        var run = from ?? Start(compiled);
        List<string> steps = [];
        List<CommandRequest> sent = [];
        while (run.Status == RunStatus.Running)
        {
            var move = RunLogic.Next(compiled, run, Context(run));

            // Asked again, the answer is the same.
            RunLogic.Next(compiled, run, Context(run)).GetType().ShouldBe(move.GetType());
            RunEvent happened;
            if (move is RunMove.Sends s)
            {
                run = run.UnderWay ? run : run.After(new RunEvent.StepStarted(s.Step.Id));
                sent.Add(s.Request);
                happened = RunLogic.Done(compiled, run, s.Step, send(s.Request));
            }
            else
            {
                happened = move.ShouldBeOfType<RunMove.Happens>().Event;
            }

            steps.Add(happened is RunEvent.StepCompleted c ? c.Step + (c.Branch is null ? "" : ":" + c.Branch) : "end");
            run = run.After(happened);
        }

        return (run, steps, sent);
    }

    [Fact]
    public void AUT_U_051_A_run_follows_its_branches_and_carries_values_from_step_to_step()
    {
        var compiled = Compile();

        var (end, steps, sent) = Run(compiled, _ => new StepResult(1, 1, "commands.failed"));
        steps.ShouldBe(["unlock", "check:then", "note", "end"]);
        (end.Status, end.Error, end.Message).ShouldBe((RunStatus.Failed, AutomationErrors.FlowFailed, "Front door failed: 1"));
        var request = sent.ShouldHaveSingleItem();
        request.Issuer.ShouldBe(new CommandIssuer.Automation(end.Automation, end.Id, _h.Robot));
        request.Arguments.GetRawText().ShouldBe("""{"mode":"unlocked"}""");
        request.Reason.ShouldBe("Door forced", "a critical command needs a reason: the name of the automation");
        request.Target.ShouldBeOfType<CommandTargetSpec.Selector>().Query.LocationsSubtree.ShouldBe([_h.BuildingA]);

        (end, steps, _) = Run(compiled, _ => new StepResult(2, 0, null));
        steps.ShouldBe(["unlock", "check:else", "end"]);
        end.Status.ShouldBe(RunStatus.Succeeded, "a way that leads nowhere ends well");

        var switched = Compile(d =>
        {
            d["nodes"]![1] = Json("""{"id":"check","type":"switch","value":"steps.unlock.total","cases":[{"branch":"one","equals":1},{"branch":"then","equals":2.0}]}""");
        });
        Run(switched, _ => new StepResult(2, 0, null)).Steps[1].ShouldBe("check:then");
        Run(switched, _ => new StepResult(3, 0, null)).Steps[1].ShouldBe("check:default");
    }

    [Fact]
    public void AUT_U_055_A_failed_step_ends_the_run_unless_the_step_or_the_automation_goes_on()
    {
        StepResult Fails(CommandRequest request) => new(0, 1, "commands.failed");

        var stops = Run(Compile(d => Node(d, 0).Remove("onFailure")), Fails);
        (stops.End.Status, stops.End.Error, stops.Steps.Count).ShouldBe((RunStatus.Failed, "commands.failed", 1));
        Run(Compile(d => { Node(d, 0).Remove("onFailure"); d["failurePolicy"] = "continue"; }), Fails).Steps.Count.ShouldBe(4);
        Run(Compile(d => { Node(d, 0)["onFailure"] = "stop"; d["failurePolicy"] = "continue"; }), Fails).Steps.Count.ShouldBe(1);

        // A decision that cannot be made has no way to go on.
        var divided = Run(Compile(d => { Node(d, 1)["condition"] = "10 / vars.failures > 1"; d["failurePolicy"] = "continue"; }), _ => new StepResult(1, 0, null));
        (divided.End.Status, divided.End.Error).ShouldBe((RunStatus.Failed, "expr.eval.division_by_zero"));

        // An unknown value never gets into a variable.
        var unknown = Compile(d => { Node(d, 2)["value"] = "trigger.payload.openFor == null ? device.name : 'x'"; Node(d, 1)["condition"] = "true"; });
        Run(unknown, _ => new StepResult(1, 0, null)).End.Error.ShouldBe(AutomationErrors.StepValueUnknown);
    }

    [Fact]
    public void AUT_U_060_A_run_ends_at_its_limits()
    {
        var short_ = Compile(d => d["limits"]!["maxSteps"] = 2);
        var (end, steps, _) = Run(short_, _ => new StepResult(0, 1, "x"));
        (end.Status, end.Error, steps.Count).ShouldBe((RunStatus.Failed, AutomationErrors.LimitsExceeded, 3));

        var compiled = Compile();
        var run = Start(compiled);
        _h.Time.Advance(TimeSpan.FromMinutes(10));
        RunLogic.Next(compiled, run, Context(run)).ShouldBeOfType<RunMove.Happens>().Event.ShouldBe(new RunEvent.Finished(RunStatus.TimedOut, AutomationErrors.LimitsExceeded, null, "unlock"));
    }

    [Fact]
    public void AUT_U_097_A_step_has_the_same_key_however_often_the_run_is_taken_up_and_every_step_another()
    {
        var compiled = Compile(d =>
        {
            d["nodes"]!.AsArray().Add(Json($$$"""{"id":"again","type":"command","target":{"deviceId":"{{trigger.device}}"},"command":"doorMode.setMode","arguments":{"mode":"normal","until":"{{trigger.time}}"}}"""));
            d["edges"]!.AsArray().Add(Json("""{"from":"check","to":"again","branch":"else"}"""));
        });
        var run = Start(compiled);
        var before = RunLogic.Next(compiled, run, Context(run)).ShouldBeOfType<RunMove.Sends>().Request;
        run = run.After(new RunEvent.StepStarted("unlock"));
        var after = RunLogic.Next(compiled, run, Context(run)).ShouldBeOfType<RunMove.Sends>().Request;
        after.ClientCommandId.ShouldBe(before.ClientCommandId);
        after.ClientCommandId!.Length.ShouldBeLessThanOrEqualTo(64);

        var sent = Run(compiled, _ => new StepResult(1, 0, null), run).Sent;
        sent.Select(s => s.ClientCommandId).Distinct().Count().ShouldBe(2);
        sent[1].Target.ShouldBe(new CommandTargetSpec.Device(_h.DoorA1));
        sent[1].Arguments.GetProperty("until").GetDateTimeOffset().ShouldBe(run.StartedAt);
        Should.Throw<InvalidOperationException>(() => run.After(new RunEvent.StepStarted("unlock")));
        Should.Throw<InvalidOperationException>(() => run.After(new RunEvent.StepCompleted("note", null)));
    }

    [Fact]
    public void AUT_U_099_A_placeholder_without_an_id_reaches_nothing_instead_of_more()
    {
        var compiled = Compile(d => Node(d, 0)["target"]!["selector"]!["locationsSubtree"]![0] = "{{vars.note}}");
        var (end, _, sent) = Run(compiled, _ => throw new InvalidOperationException("must not be sent"));
        sent.ShouldBeEmpty();
        end.Results["unlock.total"].AsInt().ShouldBe(0);

        Run(Compile(d =>
        {
            Node(d, 0)["target"]!["selector"]!["locationsSubtree"]![0] = "{{vars.note}}";
            Node(d, 0)["onFailure"] = "stop";
        }), _ => throw new InvalidOperationException("must not be sent")).End.Error.ShouldBe(AutomationErrors.StepTargetInvalid);
    }

    [Fact]
    public void AUT_U_096_A_device_has_every_member_the_compiler_accepts()
    {
        var registry = _h.Registry;
        var device = registry.GetDevice(_h.DoorA1).Value;
        _h.States.Set(_h.DoorA1, "doorPosition.position", WpValue.Enum("open"));
        bool Holds(string condition)
        {
            var compiled = Compile(d => { Node(d, 1)["condition"] = condition; });
            var objects = RunLogic.Objects(Start(compiled));
            objects["device"] = new DeviceObject(_h.States.Get(_h.DoorA1.Value).Value, device, _h.TypeOf(_h.DoorA1), registry, _h.Time.GetUtcNow());
            return compiled.Expressions["/nodes/1/condition"].Evaluate(new FlowContext(_h.Time.GetUtcNow(), SiteTimeZone.FromIana("UTC").Value, objects, (_, _) => false)).AsCondition();
        }

        foreach (var condition in new[]
        {
            "device.name == 'ac.door'", "device.type == 'ac.door' && device.isA('ac.door') && !device.isA('intrusion.zone')", "device.enabled && !device.maintenance", "size(device.tags) == 0",
            $"'{_h.BuildingA.Value}' in device.location", "device.overall == 'normal'", "device.health.connectivity == 'online' && size(device.health.faults) == 0",
            "device.quality('doorPosition.position') == 'good'", "device.changedAgo('doorPosition.position') == duration('PT1H')",
            "has(device.doorPosition) && has(device.doorPosition.position) && !has(device.lockable.lockState)", "device.doorPosition.position == 'open'",
        })
        {
            Holds(condition).ShouldBeTrue(condition);
        }
    }
}
