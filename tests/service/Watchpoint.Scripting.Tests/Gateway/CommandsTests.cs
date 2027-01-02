using System.Text.Json;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>Commands of scripts (spec SCR §7).</summary>
public sealed class CommandsTests : IDisposable
{
    private static readonly object _doors = new { types = new[] { "ac.door" } };
    private static readonly object _cameras = new { types = new[] { "video.camera" } };
    private readonly SiteHarness _site = new();

    public CommandsTests() => _site.Rights.See(_site.Robot, _site.DoorA, _site.DoorB);

    public void Dispose() => _site.Dispose();

    [Fact(DisplayName = "SCR_U_114: a command is asked for with the script, its run and its identity, and answered when it is done")]
    public async Task SCR_U_114_sends()
    {
        var run = new ScriptRun(ScriptRunId.New(), 2);
        var answer = _site.DispatchAsync(new ScriptApiCall(_site.Script, "doors", 1, _site.Robot, "1", "commands.send",
            """["Main entrance","openable.open",{"a":1},{"reason":"fire drill","priority":"background"}]""") { Run = run });
        var accepted = await _site.Commands.Accepted.Task;
        await _site.Commands.Waiting.Task;
        answer.IsCompleted.ShouldBeFalse();

        var request = _site.Commands.Requests.ShouldHaveSingleItem();
        request.Issuer.ShouldBe(new CommandIssuer.Script(ScriptId.From(_site.Script), _site.Robot, run.Id));
        request.Correlation!.Script.ShouldBe(new ScriptCause(ScriptId.From(_site.Script), run.Id, 2));
        request.Target.ShouldBe(new CommandTargetSpec.Device(_site.DoorA));
        (request.Reason, request.Priority, request.StepUpToken).ShouldBe(("fire drill", CommandPriority.Background, null));
        request.Arguments.GetRawText().ShouldBe("""{"a":1}""");

        _site.Commands.Set(accepted.Id, c => c with { State = CommandState.Dispatched });
        _site.Commands.Set(accepted.Id, c => c with { State = CommandState.Succeeded });
        var result = JsonDocument.Parse((await answer).Value).RootElement;
        result.GetProperty("id").GetString().ShouldBe(accepted.Id.Value.ToString("D"));
        result.GetProperty("device").GetProperty("name").GetString().ShouldBe("Main entrance");
        result.GetProperty("command").GetString().ShouldBe("openable.open");
        Outcome(result).ShouldBe((true, "succeeded", false, null));
    }

    [Fact(DisplayName = "SCR_U_114: outside of a run, and without options, nothing is made up")]
    public async Task SCR_U_114_no_run()
    {
        _site.Commands.AcceptedAs = CommandState.Succeeded;

        (await _site.DispatchAsync(new ScriptApiCall(_site.Script, "doors", 1, _site.Robot, "", "commands.send", """["Main entrance","openable.open"]"""))).IsSuccess.ShouldBeTrue();

        var request = _site.Commands.Requests.ShouldHaveSingleItem();
        request.Correlation!.Script.ShouldBe(new ScriptCause(ScriptId.From(_site.Script), null, 1));
        ((CommandIssuer.Script)request.Issuer).RunId.ShouldBeNull();
        (request.Reason, request.Priority).ShouldBe((null, null));
    }

    [Theory(DisplayName = "SCR_U_115: it waits for what the script asks for, and tells how it ended")]
    [InlineData("accepted", CommandState.Queued, true, null)]
    [InlineData("completed", CommandState.Failed, false, "failed")]
    [InlineData("completed", CommandState.TimedOut, false, "timedOut")]
    [InlineData("completed", CommandState.Cancelled, false, "cancelled")]
    [InlineData("completed", CommandState.Unverified, true, "succeeded")]
    [InlineData("verified", CommandState.Verified, true, "succeeded")]
    [InlineData("verified", CommandState.Unverified, false, "unverified")]
    public async Task SCR_U_115_outcomes(string until, CommandState state, bool succeeded, string? outcome)
    {
        _site.Commands.Verifies = true;
        var answer = _site.AnswerAsync("commands.send", "Main entrance", "openable.open", new { }, new { @await = until });
        var id = (await _site.Commands.Accepted.Task).Id;
        if (until != "accepted")
        {
            await _site.Commands.Waiting.Task;
            if (until == "verified")
            {
                _site.Commands.Set(id, c => c with { State = CommandState.Succeeded });
                answer.IsCompleted.ShouldBeFalse();
            }

            _site.Commands.Set(id, c => c with { State = state, Failure = state == CommandState.Failed ? new CommandFailure(default, "errors.commands.target.disabled", new Dictionary<string, string?>(), null) : null });
        }

        Outcome(await answer).ShouldBe((succeeded, outcome, false, state == CommandState.Failed ? "commands.target.disabled" : null));
    }

    [Theory(DisplayName = "SCR_U_116: one that waits for a second person comes back at once, and is not called done")]
    [InlineData("accepted")]
    [InlineData("completed")]
    [InlineData("verified")]
    public async Task SCR_U_116_approval(string until)
    {
        _site.Commands.AcceptedAs = CommandState.AwaitingApproval;

        Outcome(await _site.AnswerAsync("commands.send", "Main entrance", "openable.open", new { }, new { @await = until })).ShouldBe((false, null, true, null));
    }

    [Fact(DisplayName = "SCR_U_116: after two minutes the script goes on, and reads that the command does too")]
    public async Task SCR_U_116_two_minutes()
    {
        var answer = _site.AnswerAsync("commands.send", "Main entrance", "openable.open");
        await _site.Commands.Waiting.Task;
        _site.Time.Advance(CommandsArea.WaitsFor - TimeSpan.FromSeconds(1));
        answer.IsCompleted.ShouldBeFalse();
        _site.Time.Advance(TimeSpan.FromSeconds(1));

        Outcome(await answer).ShouldBe((false, null, false, null));
    }

    [Fact(DisplayName = "SCR_U_117: what the identity does not see is not found, and a refusal says so in the words of scripts")]
    public async Task SCR_U_117_refused()
    {
        (await _site.RefusalAsync("commands.send", "Camera 1", "openable.open")).Code.Value.ShouldBe(ScriptErrors.ApiNotFound);
        (await _site.RefusalAsync("commands.send", "Main entrance", "openable.open", new { }, new { priority = "high" })).Code.Value.ShouldBe(ScriptErrors.ApiInvalidArguments);
        _site.Commands.Requests.ShouldBeEmpty();

        _site.Commands.Answer = (_, _) => Task.FromResult<Result<CommandAccepted>>(Error.Forbidden("common.forbidden", ("permission", "commands.openable.open")));
        var refused = await _site.RefusalAsync("commands.send", "Main entrance", "openable.open");
        (refused.Code.Value, refused.Args["permission"]).ShouldBe((ScriptErrors.ApiForbidden, "commands.openable.open"));
        _site.Commands.Requests.Count.ShouldBe(1);
    }

    [Theory(DisplayName = "SCR_U_118: while the log does not answer the node asks again for the same command, and then says whether it may still happen")]
    [InlineData(PipelineErrors.OperationNotTakenCode, PipelineErrors.OperationNotTakenCode)]
    [InlineData(PipelineErrors.OperationNotConfirmedCode, ScriptErrors.ApiNotConfirmed)]
    public async Task SCR_U_118_asks_again(string answers, string told)
    {
        var asked = new SemaphoreSlim(0);
        _site.Commands.Answer = (_, _) =>
        {
            asked.Release();
            return Task.FromResult<Result<CommandAccepted>>(Error.Unavailable(answers));
        };
        var refusal = _site.RefusalAsync("commands.send", "Main entrance", "openable.open");
        await asked.WaitAsync(SiteHarness.Ct);
        _site.Time.Advance(LogAnswers.AsksFor);

        (await refusal).Code.Value.ShouldBe(told);
    }

    [Fact(DisplayName = "SCR_U_135: what went wrong for good is told at once, and that it may still happen")]
    public async Task SCR_U_135_failed()
    {
        _site.Commands.Answer = (_, _) => throw new PipelineException(PipelineErrors.OperationFailed());
        (await _site.RefusalAsync("commands.send", "Main entrance", "openable.open").WaitAsync(TimeSpan.FromSeconds(10), SiteHarness.Ct)).Code.Value.ShouldBe(ScriptErrors.ApiNotConfirmed);
        _site.Commands.Requests.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "SCR_U_118: the log answers the second time: one command")]
    public async Task SCR_U_118_same_key()
    {
        _site.Commands.AcceptedAs = CommandState.Succeeded;
        var asked = new SemaphoreSlim(0);
        _site.Commands.Answer = (n, _) =>
        {
            asked.Release();
            return n == 1 ? throw new PipelineException(PipelineErrors.OperationNotConfirmed()) : Task.FromResult<Result<CommandAccepted>>(new CommandAccepted(CommandId.New(), false, CommandState.Queued, 1));
        };
        var answer = _site.AnswerAsync("commands.send", "Main entrance", "openable.open");
        await asked.WaitAsync(SiteHarness.Ct);
        while (!answer.IsCompleted)
        {
            _site.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        Outcome(await answer).Succeeded.ShouldBeTrue();
        _site.Commands.Requests.Count.ShouldBe(2);
        _site.Commands.Requests.Select(r => r.ClientCommandId).Distinct().ShouldHaveSingleItem()!.Length.ShouldBeLessThanOrEqualTo(64);

        await _site.AnswerAsync("commands.send", "Main entrance", "openable.open");
        _site.Commands.Requests[2].ClientCommandId.ShouldNotBe(_site.Commands.Requests[0].ClientCommandId);
    }

    [Theory(DisplayName = "SCR_U_118: a refusal after an attempt that may have got through does not say that nothing happened")]
    [InlineData(PipelineErrors.OperationNotConfirmedCode, ScriptErrors.ApiNotConfirmed)]
    [InlineData(PipelineErrors.OperationNotTakenCode, ScriptErrors.ApiForbidden)]
    public async Task SCR_U_118_refused_later(string first, string told)
    {
        var asked = new SemaphoreSlim(0);
        _site.Commands.Answer = (n, _) =>
        {
            asked.Release();
            return Task.FromResult<Result<CommandAccepted>>(n == 1 ? Error.Unavailable(first) : Error.Forbidden("common.forbidden"));
        };
        var refusal = _site.RefusalAsync("commands.send", "Main entrance", "openable.open");
        await asked.WaitAsync(SiteHarness.Ct);
        while (!refusal.IsCompleted)
        {
            _site.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        (await refusal).Code.Value.ShouldBe(told);
        _site.Commands.Requests.Count.ShouldBe(2);
    }

    [Fact(DisplayName = "SCR_U_118: an error of the log that never changes is answered at once, as what it is")]
    public async Task SCR_U_118_final()
    {
        _site.Commands.Answer = (_, _) => throw new PipelineException(PipelineErrors.RecordTooLarge(Guid.NewGuid(), 2, 1));
        var refusal = _site.RefusalAsync("commands.send", "Main entrance", "openable.open");
        while (!refusal.IsCompleted)
        {
            _site.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        (await refusal).Code.Value.ShouldBe(PipelineErrors.RecordTooLargeCode);
        _site.Commands.Requests.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "SCR_U_118: the lease moves while the node asks: it may have happened")]
    public async Task SCR_U_118_lease()
    {
        using var lease = new CancellationTokenSource();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _site.Commands.Answer = async (_, ct) =>
        {
            asked.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, _site.Time, ct);
            throw new InvalidOperationException();
        };
        var answer = _site.Gateway.DispatchAsync(new ScriptApiCall(_site.Script, "doors", 1, _site.Robot, "1", "commands.send", """["Main entrance","openable.open"]"""), lease.Token);
        await asked.Task;
        await lease.CancelAsync();

        (await answer).Error.Code.Value.ShouldBe(ScriptErrors.ApiNotConfirmed);
    }

    [Fact(DisplayName = "SCR_U_119: a group takes all devices the selector gives, all or none, and names what became of each")]
    public async Task SCR_U_119_group()
    {
        var answer = _site.AnswerAsync("commands.sendGroup", _doors, "openable.open");
        var group = (await _site.Commands.Accepted.Task).Id;
        await _site.Commands.Waiting.Task;
        var request = _site.Commands.Requests.ShouldHaveSingleItem();
        request.AllOrNone.ShouldBeTrue();
        ((CommandTargetSpec.Devices)request.Target).Ids.ShouldBe([_site.DoorB, _site.DoorA]);

        // The right goes away in the middle: that one, and no other, is refused.
        _site.Commands.SetChild(group, 0, CommandState.Rejected, "common.forbidden");
        answer.IsCompleted.ShouldBeFalse();
        _site.Commands.SetChild(group, 1, CommandState.Succeeded);

        var result = await answer;
        (result.GetProperty("total").GetInt32(), result.GetProperty("succeeded").GetInt32(), result.GetProperty("failed").GetInt32()).ShouldBe((2, 1, 1));
        var each = result.GetProperty("results").EnumerateArray().ToList();
        each.Select(r => r.GetProperty("device").GetProperty("name").GetString()).ShouldBe(["Back door", "Main entrance"]);
        each.Select(Outcome).ShouldBe([(false, "rejected", false, ScriptErrors.ApiForbidden), (true, "succeeded", false, null)]);
    }

    [Fact(DisplayName = "SCR_U_119: a group that is refused names the device; no device is no error; too many are refused")]
    public async Task SCR_U_119_refused()
    {
        _site.Commands.Answer = (_, _) => Task.FromResult<Result<CommandAccepted>>(CommandErrors.StepUpNotPossible().WithArg("deviceId", _site.DoorB.Value));
        var refused = await _site.RefusalAsync("commands.sendGroup", _doors, "openable.open");
        (refused.Code.Value, refused.Args["device"]).ShouldBe(("commands.step_up.not_possible", "Back door"));

        (await _site.AnswerAsync("commands.sendGroup", _cameras, "ptz.stop")).GetProperty("total").GetInt32().ShouldBe(0);
        _site.Commands.Requests.Count.ShouldBe(1);

        _site.Rights.GrantAll(_site.Robot, "operate.devices.view");
        for (var n = 0; n <= CommandsArea.MaxDevices; n++)
        {
            _site.Registry.Add("ac.door", "Door " + n, _site.FloorA);
        }

        (await _site.RefusalAsync("commands.sendGroup", _doors, "openable.open")).Code.Value.ShouldBe(ScriptErrors.ApiTooManyResults);
        _site.Commands.Requests.Count.ShouldBe(1);
    }

    private static (bool Succeeded, string? Outcome, bool AwaitingApproval, string? Error) Outcome(JsonElement result)
    {
        var error = result.GetProperty("error");
        if (error.ValueKind == JsonValueKind.Object)
        {
            // A text, not the code again.
            error.GetProperty("message").GetString().ShouldNotBe(error.GetProperty("code").GetString());
        }

        return (result.GetProperty("succeeded").GetBoolean(), result.GetProperty("outcome").GetString(), result.GetProperty("awaitingApproval").GetBoolean(),
            error.ValueKind == JsonValueKind.Object ? error.GetProperty("code").GetString() : null);
    }
}
