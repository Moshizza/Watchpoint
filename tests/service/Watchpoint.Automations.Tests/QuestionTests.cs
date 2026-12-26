using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Questions to operators and their answers (spec AUT §7.4).</summary>
public sealed class QuestionTests : IDisposable
{
    private const string Said = """{"id":"end","type":"end","message":"{{steps.ask.answer}} {{steps.ask.answered}}"}""";
    private const string Then = """{"from":"ask","to":"end"}""";
    private static readonly Guid _guards = Guid.NewGuid();
    private static readonly Guid _desk = Guid.NewGuid();
    private readonly EngineSite _s = new();
    private readonly Caller _alice;
    private readonly Caller _bob;

    public QuestionTests()
    {
        _alice = new Caller(_s.Harness.Users.Add("Alice", UserKind.Person), SessionId.New(), ClientKind.Web);
        _bob = new Caller(_s.Harness.Users.Add("Bob", UserKind.Person), SessionId.New(), ClientKind.Desktop);
        _s.Groups.Members[_guards] = [_alice.User];
    }

    public void Dispose() => _s.Dispose();

    private static string Ask(string kind = "\"kind\":\"confirm\"", string more = "") => $$$"""
        {"id":"ask","type":"askOperator","audience":{"groups":["{{{_guards}}}"],"workstations":["{{{_desk}}}"]},{{{kind}}},
         "text":{"default":"Open {{trigger.device}}?","translations":{"fr":"Ouvrir {{trigger.device}} ?"}},"timeout":"PT5M"{{{more}}}}
        """;

    private static void Flow(JsonObject d, string nodes, string edges) => (d["nodes"], d["edges"]) = (JsonNode.Parse($"[{nodes}]"), JsonNode.Parse($"[{edges}]"));

    private async Task<(EngineNode Node, AutomationRunId Run, OpenQuestion Question)> AskedAsync(string ask, string nodes = Said, string edges = Then)
    {
        var id = await _s.PublishAsync(d => Flow(d, $"{ask},{nodes}", edges));
        var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => node.Questions.For(_alice).Count == 1, "it asks");
        return (node, run, node.Questions.For(_alice)[0]);
    }

    private static Task<Result> AnswerAsync(EngineNode node, OpenQuestion question, Caller caller, string? answer) => node.Questions.AnswerAsync(question.Run.Id, question.Step.Number, answer, caller, Harness.Ct);

    private string Message() => _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished)[^1].Message!;

    [Fact]
    public void AUT_U_145_A_question_is_read_and_what_is_wrong_is_named()
    {
        var h = _s.Harness;
        IEnumerable<string> Problems(string ask) => h.Compile(h.Document(d => Flow(d, $"{ask},{Said}", Then))).Problems.Lines();

        Problems(Ask()).ShouldBeEmpty();
        const string Choose = """ "kind":"choose","options":[{"key":"open","label":{"default":"Open"}},{"key":"wait","label":{"default":"Wait"}}]""";
        Problems(Ask(Choose, ""","default":"wait","onFailure":"continue" """)).ShouldBeEmpty();
        Problems(Ask(Choose, ""","default":"later" """)).ShouldBe(["common.value.not_allowed /nodes/0/default"]);
        Problems(Ask(more: ""","default":"maybe" """)).ShouldBe(["common.value.not_allowed /nodes/0/default"]);
        Problems(Ask(more: ""","options":[] """)).ShouldBe(["common.value.not_allowed /nodes/0/options"]);
        Problems(Ask("\"kind\":\"choose\"")).ShouldBe(["common.value.required /nodes/0/options"]);
        Problems(Ask().Replace("PT5M", "PT10M", StringComparison.Ordinal)).ShouldBe(["common.value.out_of_range /nodes/0/timeout"]);
        Problems(Ask().Replace("Ouvrir {{trigger.device}}", "Ouvrir {{trigger.door}}", StringComparison.Ordinal)).ShouldBe(["aut.placeholder.unknown /nodes/0/text/translations/fr"]);
        Problems("""{"id":"ask","type":"askOperator","audience":{},"kind":"text","text":{"default":"Why?"},"timeout":"PT5M"}""").ShouldBe(["common.value.required /nodes/0/audience"]);
    }

    [Fact]
    public async Task AUT_U_146_Who_is_asked_sees_the_question_on_any_node_and_the_first_answer_counts()
    {
        var (node, run, question) = await AskedAsync(Ask());
        await using var a = node;
        await using var b = await EngineNode.CreateAsync(_s);
        await b.Journal.CatchUpAsync(Harness.Ct);
        var there = b.Questions.For(_alice).ShouldHaveSingleItem();
        (there.Question.Text.Default, there.Question.Text.Resolve("fr")).ShouldBe(($"Open {_s.Harness.DoorA1.Value}?", $"Ouvrir {_s.Harness.DoorA1.Value} ?"));

        // Bob is not a guard, unless he sits at the desk; without the right nobody is asked.
        b.Questions.For(_bob).ShouldBeEmpty();
        var atDesk = _bob with { Workstation = _desk.ToString() };
        b.Questions.For(atDesk).Count.ShouldBe(1);
        _s.Harness.Rights.Denied.Add((_bob.User, "automations.answer", null));
        b.Questions.For(atDesk).ShouldBeEmpty();
        (await AnswerAsync(b, question, atDesk, "yes")).Error.Code.Value.ShouldBe(AutomationErrors.TaskOver);
        _s.Harness.Rights.Denied.Clear();

        (await AnswerAsync(b, question, _alice, "maybe")).Error.FieldErrors.Single().Code.Value.ShouldBe("common.value.not_allowed");
        (await AnswerAsync(b, question, _alice, " ")).Error.FieldErrors.Single().Code.Value.ShouldBe("common.value.required");

        // Both at once, on two nodes: the log decides.
        var both = await Task.WhenAll(AnswerAsync(b, question, _alice, "yes"), AnswerAsync(a, question, atDesk, "no"));
        both.Count(r => r.IsSuccess).ShouldBe(1);
        both.Single(r => !r.IsSuccess).Error.Code.Value.ShouldBe(AutomationErrors.TaskOver);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the run goes on");
        Message().ShouldBe(both[0].IsSuccess ? "yes true" : "no true");
        a.Questions.For(_alice).ShouldBeEmpty();
        var audit = _s.Audit.Records.ShouldHaveSingleItem();
        (audit.Action.Value, audit.CorrelationId, audit.Details!.Value.GetProperty("answer").GetString()).ShouldBe(("automations.answered", run.Value, both[0].IsSuccess ? "yes" : "no"));
    }

    [Fact]
    public async Task AUT_U_147_Without_an_answer_the_default_counts_or_the_step_fails()
    {
        await using (var node = (await AskedAsync(Ask(more: ""","default":"no" """))).Node)
        {
            var question = node.Questions.For(_alice)[0];
            await _s.UntilAsync(() => _s.Ended().Count == 1, "five minutes", TimeSpan.FromSeconds(1));
            Message().ShouldBe("no false");
            (await AnswerAsync(node, question, _alice, "yes")).Error.Code.Value.ShouldBe(AutomationErrors.TaskOver);
        }

        await using var other = (await AskedAsync(Ask())).Node;
        await _s.UntilAsync(() => _s.Ended().Count == 2, "five minutes", TimeSpan.FromSeconds(1));
        _s.Ended()[^1].ShouldBe("Failed aut.step.not_answered");
    }

    [Fact]
    public async Task AUT_U_148_A_question_waits_over_a_takeover_and_a_pause_and_an_answer_given_meanwhile_counts()
    {
        var (first, run, question) = await AskedAsync(Ask());
        await first.StopAsync();
        await using var second = await EngineNode.CreateAsync(_s);
        await second.Journal.CatchUpAsync(Harness.Ct);
        (await second.Control.HoldAsync(run, _alice, Harness.Ct)).IsSuccess.ShouldBeTrue();
        (await AnswerAsync(second, question, _alice, "yes")).IsSuccess.ShouldBeTrue();
        second.TakeLease();
        await _s.PassAsync(TimeSpan.FromSeconds(3));
        (second.Store.Find(run)!.Places.Single(), _s.Ended().Count).ShouldBe(("end", 0));
        (await second.Control.ResumeAsync(run, _alice, Harness.Ct)).IsSuccess.ShouldBeTrue();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it goes on");
        Message().ShouldBe("yes true");
        await first.DisposeAsync();
    }

    [Fact]
    public void AUT_U_149_An_answer_logged_just_before_the_time_was_over_is_not_lost()
    {
        var question = new Question(new([_alice.User.Value], [], []), Internal.Document.QuestionKind.Confirm, Watchpoint.Kernel.Text.LocalizedName.Of("Open?"), []);
        var run = new RunState(AutomationRunId.New(), AutomationId.New(), 1, [], DateTimeOffset.UnixEpoch, new Dictionary<string, WpValue>(), new Dictionary<string, WpValue>(), new Dictionary<string, WpValue>(),
                RunState.At("ask"), RequestedAt: DateTimeOffset.UnixEpoch)
            .After(new RunEvent.StepStarted(string.Empty, 1, "ask") { Question = question })
            .After(new RunEvent.TaskAnswered(1, new GivenAnswer(_alice.User, "Alice", "yes")));

        // The second answer, and what the engine decided without having seen the first one.
        Should.Throw<InvalidOperationException>(() => run.After(new RunEvent.TaskAnswered(1, new GivenAnswer(_bob.User, "Bob", "no"))));
        Should.Throw<InvalidOperationException>(() => run.After(new RunEvent.StepCompleted(string.Empty, 1, "ask", null) { Results = new Dictionary<string, WpValue> { ["answered"] = WpValue.Bool(false) } }));
        Should.Throw<InvalidOperationException>(() => run.After(new RunEvent.StepCompleted(string.Empty, 1, "ask", null, null, AutomationErrors.StepNotAnswered)));
        Should.Throw<InvalidOperationException>(() => run.After(new RunEvent.Finished(RunStatus.Failed, AutomationErrors.StepNotAnswered, null, "ask")));
        run.After(new RunEvent.StepCompleted(string.Empty, 1, "ask", null) { Results = new Dictionary<string, WpValue> { ["answered"] = WpValue.Bool(true) } }).Places.ShouldBeEmpty();
        run.After(new RunEvent.Finished(RunStatus.Cancelled, AutomationErrors.RunCancelled, null, "ask")).Status.ShouldBe(RunStatus.Cancelled);
    }

    [Fact]
    public async Task AUT_U_150_What_somebody_writes_is_neither_kept_in_the_history_nor_in_the_audit()
    {
        var (node, _, question) = await AskedAsync(Ask("\"kind\":\"text\""));
        await using var a = node;
        (await AnswerAsync(a, question, _alice, new string('x', 501))).Error.FieldErrors.Single().Code.Value.ShouldBe("common.value.too_long");
        (await AnswerAsync(a, question, _alice, "Mr Smith is waiting")).IsSuccess.ShouldBeTrue();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it goes on");
        var end = _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Single();
        (end.Message, end.Personal).ShouldBe(("Mr Smith is waiting true", true));
        _s.Audit.Records.Single().Details!.Value.GetRawText().ShouldNotContain("Smith");
    }
}
