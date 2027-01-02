using System.Text.Json;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>Scripts that start automations (SCR §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class AutomationsTests : IDisposable
{
    private readonly FakeStarts _starts = new();
    private readonly FakeLogger<AutomationsArea> _log = new();
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
    private readonly SiteHarness _site;

    public AutomationsTests() => _site = new SiteHarness(new AutomationsArea(_starts, new ScriptErrorTexts(), _time, _log));

    public void Dispose() => _site.Dispose();

    [Fact]
    public async Task SCR_U_158_An_automation_is_started_as_the_identity_with_script_and_run()
    {
        var run = new ScriptRun(ScriptRunId.New(), 4);
        var answer = await _site.DispatchAsync(new ScriptApiCall(_site.Script, "doors", 1, _site.Robot, "1", "automations.start", """["lock-up",{"door":"x"}]""") { Run = run });
        var (start, id) = _starts.Started.ShouldHaveSingleItem();
        answer.Value.ShouldBe($$"""{"run":"{{id.Value}}"}""");
        (start.Automation, start.Identity, start.Caller, start.Alarm, start.Cause).ShouldBe((_starts.Automation, _site.Robot, "script.doors", null, null));
        start.Script.ShouldBe(new ScriptCause(ScriptId.From(_site.Script), run.Id, 4));
        start.Parameters!.Value.GetRawText().ShouldBe("""{"door":"x"}""");
        _starts.Waited.ShouldBe([false]);

        var ended = await _site.AnswerAsync("automations.run", "lock-up");
        (ended.GetProperty("succeeded").GetBoolean(), ended.GetProperty("error").ValueKind, ended.GetProperty("run").GetGuid()).ShouldBe((true, JsonValueKind.Null, _starts.Started[1].Run.Value));
        _starts.Started[1].Start.Reason.ShouldNotBe(start.Reason, "another call is another start");

        // It ran and failed: an answer, not an error.
        _starts.Outcome = new AutomationOutcome(true, AutomationErrors.RunCancelled);
        var error = (await _site.AnswerAsync("automations.run", "lock-up")).GetProperty("error");
        error.GetProperty("code").GetString().ShouldBe(AutomationErrors.RunCancelled);
        error.GetProperty("message").GetString().ShouldNotBe(AutomationErrors.RunCancelled, "the text, not the code");
    }

    [Fact]
    public async Task SCR_U_159_What_does_not_start_is_told_with_its_reason()
    {
        async Task<(string, object?)> Said(string method, params object[] arguments) => await _site.RefusalAsync(method, arguments) is var e ? (e.Code.Value, e.Args.Values.FirstOrDefault()) : default;
        (await Said("automations.start", "other")).ShouldBe((ScriptErrors.ApiNotFound, "other"));
        _starts.Started.ShouldBeEmpty();

        // The rules for starts refused it.
        _starts.Outcome = new AutomationOutcome(false, AutomationErrors.StartDisabled);
        (await Said("automations.start", "lock-up")).Item1.ShouldBe(AutomationErrors.StartDisabled);
        (await Said("automations.run", "lock-up")).Item1.ShouldBe(AutomationErrors.StartDisabled);
        _starts.Outcome = null;
        (await Said("automations.start", "lock-up")).Item1.ShouldBe(ScriptErrors.ApiNotConfirmed);
        (await Said("automations.run", "lock-up")).Item1.ShouldBe(ScriptErrors.ApiNotConfirmed);

        _starts.Refusal = Error.Forbidden(AutomationErrors.IdentityMissingRights, ("permission", AutomationPermissions.Run));
        (await Said("automations.start", "lock-up")).ShouldBe((ScriptErrors.ApiForbidden, AutomationPermissions.Run));
        _starts.Refusal = Error.Conflict(AutomationErrors.CallNotCalled, ("automation", "Lock up"));
        (await Said("automations.start", "lock-up")).ShouldBe((AutomationErrors.CallNotCalled, "Lock up"));
        _starts.Refusal = CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/parameters/door")]);
        var refused = await _site.RefusalAsync("automations.start", "lock-up");
        (refused.Code.Value, refused.FieldErrors.ShouldHaveSingleItem().Path).ShouldBe((ScriptErrors.ApiInvalidArguments, "/1/door"));
    }

    [Fact]
    public async Task SCR_U_160_A_script_does_not_wait_longer_than_it_says()
    {
        _starts.Hangs = true;
        var waits = _site.RefusalAsync("automations.run", "lock-up", null, new { timeoutSeconds = 5 });
        _time.Advance(TimeSpan.FromSeconds(4));
        waits.IsCompleted.ShouldBeFalse();
        _time.Advance(TimeSpan.FromSeconds(1));
        var late = await waits;
        (late.Code.Value, late.Args["seconds"]).ShouldBe((ScriptErrors.ApiTimeout, 5));

        var undecided = _site.RefusalAsync("automations.start", "lock-up");
        _time.Advance(AutomationsArea.DecidedWithin);
        (await undecided).Code.Value.ShouldBe(ScriptErrors.ApiNotConfirmed);
    }

    [Fact]
    public async Task SCR_U_161_A_script_cannot_use_up_the_starts_of_the_site()
    {
        await _site.RefusalAsync("automations.start", "other");
        for (var i = 0; i < AutomationsArea.PerMinute; i++)
        {
            await _site.AnswerAsync("automations.start", "lock-up");
        }

        var refused = await _site.RefusalAsync("automations.start", "lock-up");
        (refused.Code.Value, refused.Args["max"]).ShouldBe((ScriptErrors.LimitAutomations, AutomationsArea.PerMinute));
        await _site.RefusalAsync("automations.run", "lock-up");
        _log.Entries.ShouldHaveSingleItem();
        _starts.Started.Count.ShouldBe(AutomationsArea.PerMinute);
        _time.Advance(TimeSpan.FromSeconds(1));
        await _site.AnswerAsync("automations.start", "lock-up");
    }

    /// <summary>One automation, <c>lock-up</c>.</summary>
    private sealed class FakeStarts : IAutomationStarts
    {
        public AutomationId Automation { get; } = AutomationId.New();

        public List<(AutomationStart Start, AutomationRunId Run)> Started { get; } = [];

        public List<bool> Waited { get; } = [];

        public AutomationOutcome? Outcome { get; set; } = new(true, null);

        public Error? Refusal { get; set; }

        public bool Hangs { get; set; }

        public AutomationId? Find(UserId user, string keyOrId) => keyOrId == "lock-up" ? Automation : null;

        public Task<Result<AutomationRunId>> StartAsync(AutomationStart start, CancellationToken ct)
        {
            if (Refusal is { } error)
            {
                return Task.FromResult<Result<AutomationRunId>>(error);
            }

            Started.Add((start with { Parameters = start.Parameters?.Clone() }, AutomationRunId.New()));
            return Task.FromResult<Result<AutomationRunId>>(Started[^1].Run);
        }

        public async Task<AutomationOutcome?> WaitAsync(AutomationRunId run, bool untilEnded, CancellationToken ct)
        {
            Waited.Add(untilEnded);
            if (Hangs)
            {
                await new TaskCompletionSource().Task.WaitAsync(ct);
            }

            return Outcome;
        }

        public Result Check(AutomationId automation, JsonElement? parameters, bool byHand, IDraftView? draft = null) => throw new NotSupportedException();

        public bool May(UserId user, AutomationId automation, IDraftView? draft = null) => throw new NotSupportedException();

        public bool NeedsProof(AutomationId automation, IDraftView? draft = null) => throw new NotSupportedException();
    }
}
