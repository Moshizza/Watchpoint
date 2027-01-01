using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Commands.Contracts;
using Watchpoint.Expressions;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Shared;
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
        compiled.Automation.Variables.ToDictionary(v => v.Name, v => v.Initial), new Dictionary<string, WpValue>(), RunState.At(compiled.Graph.Start));

    private FlowContext Context(RunState run) => new(_h.Time.GetUtcNow(), SiteTimeZone.FromIana("UTC").Value, RunLogic.Objects(run), (_, _) => false);

    /// <summary>Runs to the end, sends commands to a fake that answers, lets time go by for steps that wait, and writes down what happened.</summary>
    private (RunState End, List<string> Steps, List<CommandRequest> Sent) Run(CompiledAutomation compiled, Func<CommandRequest, StepResult?> send, RunState? from = null, Action? second = null)
    {
        var run = from ?? Start(compiled);
        List<string> steps = [];
        List<CommandRequest> sent = [];
        while (run.Status == RunStatus.Running)
        {
            var moves = RunLogic.Next(compiled, run, Context(run));

            // Asked again, the answer is the same.
            RunLogic.Next(compiled, run, Context(run)).Select(m => m.GetType()).ShouldBe(moves.Select(m => m.GetType()));
            if (moves is [RunMove.Happens { Event: var happened }])
            {
                Note(happened);
                run = run.After(happened, _h.Time.GetUtcNow());
                continue;
            }

            var commands = moves.OfType<RunMove.Sends>().ToList();
            if (commands.Find(c => run.Strands[c.Strand].Current is null) is { } begins)
            {
                run = run.After(new RunEvent.StepStarted(begins.Strand, run.Steps + 1, begins.Step.Id), _h.Time.GetUtcNow());
                sent.Add(begins.Request!);
                continue;
            }

            // Each command is asked for its answer; one that has none lets the others go on.
            var before = run;
            foreach (var c in commands)
            {
                if (send(c.Request!) is { } answer)
                {
                    if (sent.TrueForAll(s => s.ClientCommandId != c.Request!.ClientCommandId))
                    {
                        sent.Add(c.Request!);
                    }

                    var done = RunLogic.Done(compiled, run, c.Strand, c.Step, answer);
                    Note(done);
                    run = run.After(done, _h.Time.GetUtcNow());
                    break;
                }
            }

            if (ReferenceEquals(before, run))
            {
                _h.Time.Advance(TimeSpan.FromSeconds(1));
                second?.Invoke();
            }
        }

        return (run, steps, sent);

        void Note(RunEvent e)
        {
            switch (e)
            {
                case RunEvent.StepCompleted c:
                    steps.Add(c.Step + (c.Branch is null ? "" : ":" + c.Branch));
                    break;
                case RunEvent.Finished:
                    steps.Add("end");
                    break;
            }
        }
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
        RunLogic.Next(compiled, run, Context(run)).Single().ShouldBeOfType<RunMove.Happens>().Event.ShouldBe(new RunEvent.Finished(RunStatus.TimedOut, AutomationErrors.LimitsExceeded, null, "unlock"));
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
        var before = RunLogic.Next(compiled, run, Context(run)).Single().ShouldBeOfType<RunMove.Sends>().Request!;
        run = run.After(new RunEvent.StepStarted("", run.Steps + 1, "unlock"));
        var after = RunLogic.Next(compiled, run, Context(run)).Single().ShouldBeOfType<RunMove.Sends>().Request!;
        after.ClientCommandId.ShouldBe(before.ClientCommandId);
        after.ClientCommandId!.Length.ShouldBeLessThanOrEqualTo(64);

        var sent = Run(compiled, _ => new StepResult(1, 0, null), run).Sent;
        sent.Select(s => s.ClientCommandId).Distinct().Count().ShouldBe(2);
        sent[1].Target.ShouldBe(new CommandTargetSpec.Device(_h.DoorA1));
        sent[1].Arguments.GetProperty("until").GetDateTimeOffset().ShouldBe(run.StartedAt);
        Should.Throw<InvalidOperationException>(() => run.After(new RunEvent.StepStarted("", run.Steps + 1, "unlock")));
        Should.Throw<InvalidOperationException>(() => run.After(new RunEvent.StepCompleted("", 1, "note", null)));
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
            objects["device"] = new DeviceObject(_h.States.Get(_h.DoorA1.Value).Value, device, _h.TypeOf(_h.DoorA1), registry, _h.Time.GetUtcNow(), (_, value) => value);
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

    [Fact]
    public void AUT_U_182_The_shared_device_vectors_hold_in_flows()
    {
        var now = _h.Time.GetUtcNow();
        var compiler = new ServiceCollection().AddWatchpointExpressions().BuildServiceProvider().GetRequiredService<IExpressionCompiler>();
        var device = _h.Registry.GetDevice(_h.DoorA1).Value;
        foreach (var v in DeviceVectors.Read(now).Vectors)
        {
            var compiled = compiler.Compile(v.Source, new ExpressionEnvironment { DeviceTypes = v.CompiledFor, AttributesUnchecked = v.Stored }, ExpectedType.Bool);
            compiled.Success.ShouldBeTrue(v.Id);
            var objects = new Dictionary<string, IExprObject> { ["device"] = new DeviceObject(v.State, v.Of(device), v.Type, _h.Registry, now, (_, value) => value) };
            compiled.Expression!.Evaluate(new FlowContext(now, SiteTimeZone.FromIana("UTC").Value, objects, (_, _) => false)).AsCondition().ShouldBe(v.Result, v.Id);
        }
    }

    [Fact]
    public void AUT_U_183_A_run_has_its_device_also_without_a_state()
    {
        _h.States.Unknown.Add(_h.DoorA1.Value);
        var trigger = new Dictionary<string, WpValue> { ["device"] = WpValue.String(_h.DoorA1.Value.ToString("D")) };

        var device = _h.Devices.Of(trigger, _h.Time.GetUtcNow()).ShouldNotBeNull();

        device.TryGetMember("type", out var type).ShouldBeTrue();
        type.ShouldBe(WpValue.String("ac.door"));
        device.TryGetMember("overall", out _).ShouldBeFalse();
    }

    private const string Unlock = """{"id":"NAME","type":"command","target":{"deviceId":"{{trigger.device}}"},"command":"doorMode.setMode","arguments":{"mode":"unlocked"},"reason":"NAME"}""";

    private static string Cmd(string id) => Unlock.Replace("NAME", id, StringComparison.Ordinal);

    private CompiledAutomation Flow(string nodes, string edges = "", Action<JsonObject>? change = null) => Compile(d =>
    {
        d["nodes"] = JsonNode.Parse($"[{nodes}]");
        d["edges"] = JsonNode.Parse($"[{edges}]");
        d["limits"] = Json("""{"maxDuration":"PT1H"}""");
        change?.Invoke(d);
    });

    [Fact]
    public void AUT_U_052_Repeat_goes_through_its_steps_as_often_as_it_says_each_with_its_own_key()
    {
        var compiled = Flow($$$"""
            {"id":"three","type":"repeat","count":3,"body":{"nodes":[{{{Cmd("open")}}},{"id":"pause","type":"wait","duration":"PT5S"}],"edges":[{"from":"open","to":"pause"}]}},
            {"id":"count","type":"setVariable","variable":"failures","value":"steps.open.total + 1"}
            """, """{"from":"three","to":"count"}""");
        var from = _h.Time.GetUtcNow();
        var (end, steps, sent) = Run(compiled, _ => new StepResult(1, 0, null));
        steps.ShouldBe(["open", "pause", "open", "pause", "open", "pause", "three", "count", "end"]);
        sent.Select(s => s.ClientCommandId).Distinct().Count().ShouldBe(3);
        (_h.Time.GetUtcNow() - from).ShouldBe(TimeSpan.FromSeconds(15));
        (end.Status, end.Vars["failures"].AsInt(), end.Steps).ShouldBe((RunStatus.Succeeded, 2, 8));

        // Its rounds count for the most steps of a run.
        Run(Flow("""{"id":"many","type":"repeat","count":100,"body":{"nodes":[{"id":"again","type":"repeat","count":100,"body":{"nodes":[{"id":"x","type":"if","condition":"true"}]}}]}}"""),
            _ => null).End.ShouldSatisfyAllConditions(e => e.Error.ShouldBe(AutomationErrors.LimitsExceeded), e => e.Steps.ShouldBe(500));
    }

    [Fact]
    public void AUT_U_053_Wait_until_goes_on_when_the_condition_holds_or_its_time_is_over_and_unknown_is_not_true()
    {
        const string Wait = """{"id":"closed","type":"waitUntil","condition":"trigger.severity == 'fault'","timeout":"PT30S"},{"id":"ok","type":"end","message":"ok"}""";
        const string Edge = """{"from":"closed","to":"ok","branch":"met"}""";
        var compiled = Flow(Wait, Edge);
        var from = _h.Time.GetUtcNow();
        Run(compiled, _ => null).ShouldSatisfyAllConditions(r => r.Steps.ShouldBe(["closed:timeout", "end"]), r => r.End.Message.ShouldBeNull());
        (_h.Time.GetUtcNow() - from).ShouldBe(TimeSpan.FromSeconds(30));

        var run = Start(compiled);
        run = run with { Trigger = new Dictionary<string, WpValue>(run.Trigger) { ["severity"] = WpValue.String("fault") } };
        Run(compiled, _ => null, run).ShouldSatisfyAllConditions(r => r.Steps.ShouldBe(["closed:met", "end"]), r => r.End.Message.ShouldBe("ok"));
    }

    [Fact]
    public void AUT_U_125_Parallel_waits_for_all_its_ways_or_goes_on_with_the_first_one()
    {
        CompiledAutomation Ways(string join) => Flow($$$"""
            {"id":"both","type":"parallel","join":"{{{join}}}","branches":[
              {"name":"left","nodes":[{{{Cmd("open")}}},{"id":"soon","type":"wait","duration":"PT5S"}],"edges":[{"from":"open","to":"soon"}]},
              {"name":"right","nodes":[{"id":"late","type":"wait","duration":"PT20S"},{{{Cmd("close")}}}],"edges":[{"from":"late","to":"close"}]}]},
            {"id":"after","type":"setVariable","variable":"failures","value":"1"}
            """, """{"from":"both","to":"after"}""");
        var from = _h.Time.GetUtcNow();
        Run(Ways("all"), _ => new StepResult(1, 0, null)).ShouldSatisfyAllConditions(
            r => r.Steps.ShouldBe(["open", "soon", "late", "close", "both", "after", "end"]), r => r.Sent.Select(s => s.ClientCommandId).Distinct().Count().ShouldBe(2),
            r => r.End.Strands.Keys.ShouldHaveSingleItem());
        (_h.Time.GetUtcNow() - from).ShouldBe(TimeSpan.FromSeconds(20));

        // The other way ends: what it waited for does not count any more, and it sends nothing.
        from = _h.Time.GetUtcNow();
        var any = Ways("any");
        Run(any, _ => new StepResult(1, 0, null)).ShouldSatisfyAllConditions(r => r.Steps.ShouldBe(["open", "soon", "both", "after", "end"]), r => r.Sent.Count.ShouldBe(1));
        (_h.Time.GetUtcNow() - from).ShouldBe(TimeSpan.FromSeconds(5));

        // A failure in one way ends the run, unless something catches it.
        Run(Ways("all"), _ => new StepResult(0, 1, "x")).End.ShouldSatisfyAllConditions(e => e.Status.ShouldBe(RunStatus.Failed), e => e.Error.ShouldBe("x"));
    }

    [Fact]
    public void AUT_U_054_Try_takes_its_way_for_failures_with_what_failed_and_ends_what_is_under_way_in_it()
    {
        string Try(string inside, string edges = "") => $$$"""
            {"id":"safe","type":"try","body":{"nodes":[{{{inside}}}],"edges":[{{{edges}}}]}},
            {"id":"well","type":"end","message":"done"},
            {"id":"badly","type":"end","message":"{{steps.open.failed}} failed"}
            """;
        const string Edges = """{"from":"safe","to":"well","branch":"done"},{"from":"safe","to":"badly","branch":"failed"}""";
        var simple = Flow(Try(Cmd("open") + "," + Cmd("then"), """{"from":"open","to":"then"}"""), Edges);
        Run(simple, _ => new StepResult(1, 0, null)).ShouldSatisfyAllConditions(r => r.Steps.ShouldBe(["open", "then", "safe:done", "end"]), r => r.End.Message.ShouldBe("done"));
        Run(simple, _ => new StepResult(1, 2, "x")).ShouldSatisfyAllConditions(r => r.Steps.ShouldBe(["safe:failed", "end"]), r => r.End.Message.ShouldBe("2 failed"),
            r => r.End.Status.ShouldBe(RunStatus.Succeeded));

        // Also a decision that cannot be made, and a failure deep inside; the nearest one catches it.
        Run(Flow(Try("""{"id":"open","type":"command","target":{"deviceId":"{{trigger.device}}"},"command":"doorMode.setMode","arguments":{"mode":"unlocked"}},{"id":"divide","type":"if","condition":"10 / vars.failures > 1"}""",
            """{"from":"open","to":"divide"}"""), Edges), _ => new StepResult(1, 0, null)).Steps.ShouldBe(["open", "safe:failed", "end"]);
        var deep = Flow(Try($$$"""
            {"id":"both","type":"parallel","join":"all","branches":[{"name":"a","nodes":[{"id":"long","type":"wait","duration":"PT10M"}]},
              {"name":"b","nodes":[{"id":"inner","type":"try","body":{"nodes":[{{{Cmd("open")}}}]}},{{{Cmd("again")}}}],"edges":[{"from":"inner","to":"again","branch":"failed"}]}]}
            """), Edges);
        var compiledRun = Start(deep);
        List<RunEvent.StepCompleted> completed = [];
        while (compiledRun.Status == RunStatus.Running)
        {
            var moves = RunLogic.Next(deep, compiledRun, Context(compiledRun));
            var happens = moves is [RunMove.Happens h] ? h.Event
                : moves.OfType<RunMove.Sends>().Single() is var c && compiledRun.Strands[c.Strand].Current is null ? new RunEvent.StepStarted(c.Strand, compiledRun.Steps + 1, c.Step.Id)
                : RunLogic.Done(deep, compiledRun, c.Strand, c.Step, new StepResult(0, 1, "x"));
            completed.AddRange(happens is RunEvent.StepCompleted done ? [done] : []);
            compiledRun = compiledRun.After(happens, _h.Time.GetUtcNow());
        }

        completed.Select(c => $"{c.Step}:{c.Branch} {c.Cause} {string.Join(" ", c.Stopped.Select(s => $"{s.Number}={s.Error}"))}").ShouldBe(
            ["inner:failed open 5=x", $"safe:failed again 2={AutomationErrors.StepStopped} 3={AutomationErrors.StepStopped} 6=x"]);
        compiledRun.Message.ShouldBe("1 failed");
    }

    [Fact]
    public void AUT_U_126_A_run_that_is_held_ends_what_is_under_way_and_begins_nothing_and_the_time_does_not_count()
    {
        var compiled = Flow($$$"""{"id":"wait","type":"wait","duration":"PT5S"},{{{Cmd("open")}}}""", """{"from":"wait","to":"open"}""", d => d["limits"] = Json("""{"maxDuration":"PT1M"}"""));
        var run = Start(compiled);
        var began = run.StartedAt;
        run = run.After(((RunMove.Happens)RunLogic.Next(compiled, run, Context(run)).Single()).Event, began).After(new RunEvent.Held(UserId.New()), began.AddSeconds(1));
        _h.Time.Advance(TimeSpan.FromHours(3));
        run = run.After(((RunMove.Happens)RunLogic.Next(compiled, run, Context(run), mayBegin: false).Single()).Event, _h.Time.GetUtcNow());
        run.Places.ShouldBe(["open"]);
        RunLogic.Next(compiled, run, Context(run), mayBegin: false).Single().ShouldBeOfType<RunMove.Stands>();

        // Maintenance as well: it goes on when nobody holds it any more, and the time is counted once.
        run = run.After(new RunEvent.Held(null), began.AddHours(2));
        Should.Throw<InvalidOperationException>(() => run.After(new RunEvent.Held(null), began.AddHours(2)));
        run = run.After(new RunEvent.Resumed(ByMaintenance: false), began.AddHours(3));
        (run.IsHeld, run.HeldSince).ShouldBe((true, began.AddSeconds(1)));
        run = run.After(new RunEvent.Resumed(ByMaintenance: true), began.AddHours(4));
        (run.IsHeld, run.HeldFor, run.RanFor(began.AddHours(4).AddSeconds(9))).ShouldBe((false, TimeSpan.FromHours(4) - TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10)));
        _h.Time.Advance(began.AddHours(4) - _h.Time.GetUtcNow());
        RunLogic.Next(compiled, run, Context(run)).Single().ShouldBeOfType<RunMove.Sends>();
    }
}
