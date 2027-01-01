using System.Text.Json;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>Commands of scripts (SCR §7 <c>commands</c>). Who may send what, and with what, the command service decides as for everybody (CMD §5).</summary>
internal sealed class CommandsArea(
    ICommandService commands, ICommandOutcomes outcomes, IRegistryReader registry, SiteNames names, Selectors selectors, ScriptErrorTexts texts, TimeProvider time) : IScriptApiArea
{
    /// <summary>The devices of one call.</summary>
    public const int MaxDevices = 500;

    /// <summary>How long it asks while the log does not answer.</summary>
    public static readonly TimeSpan AsksFor = TimeSpan.FromSeconds(30);

    /// <summary>How long a call waits for the outcome. A command can wait in its queue for longer: the script then reads that it goes on.</summary>
    public static readonly TimeSpan WaitsFor = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan _retry = TimeSpan.FromSeconds(1);
    private static readonly PermissionCode _view = PermissionCode.FromTrusted("operate.devices.view");

    public IReadOnlyList<ScriptApiMethod> Methods => [new("commands.send", SendAsync), new("commands.sendGroup", SendGroupAsync, Cost: 20)];

    private async Task<Result<string>> SendAsync(ScriptCall call, CancellationToken ct)
    {
        var sight = await call.Identity.GetVisibleScopeAsync(_view, ct).ConfigureAwait(false);
        if (!names.Device(call.Arguments[0], sight).TryGetValue(out var device, out var error)
            || !Request(call, new CommandTargetSpec.Device(device.Id)).TryGetValue(out var request, out error)
            || !(await AskAsync(request, ct).ConfigureAwait(false)).TryGetValue(out var accepted, out error))
        {
            return error;
        }

        var until = Until(call);
        var command = until == Wait.Accepted ? null
            : await WaitAsync(c => outcomes.UntilAsync(accepted.Id, now => IsOver(now.State, now.Verification is not null, until), c), ct).ConfigureAwait(false);
        command ??= commands.Get(accepted.Id).TryGetValue(out var known, out _) ? known : null;
        return ScriptJson.Write(ResultOf(call, device.Id, request.Path, accepted.Id, command, command?.State ?? accepted.State, null, until));
    }

    private async Task<Result<string>> SendGroupAsync(ScriptCall call, CancellationToken ct)
    {
        var sight = await call.Identity.GetVisibleScopeAsync(_view, ct).ConfigureAwait(false);
        if (!selectors.Read(call.Arguments[0], sight).TryGetValue(out var query, out var error))
        {
            return error;
        }

        var page = registry.QueryDevices(query, new PageRequest(MaxDevices));
        if (page.NextCursor is not null)
        {
            return Error.Unprocessable(ScriptErrors.ApiTooManyResults, ("max", MaxDevices));
        }

        if (page.Items.Count == 0)
        {
            return ScriptJson.Write(new ScriptCommandGroupResult(0, 0, 0, []));
        }

        if (!Request(call, new CommandTargetSpec.Devices([.. page.Items.Select(d => d.Id)])).TryGetValue(out var request, out error)
            || !(await AskAsync(request with { AllOrNone = true }, ct).ConfigureAwait(false)).TryGetValue(out var accepted, out error))
        {
            return error;
        }

        var until = Until(call);
        var group = until == Wait.Accepted ? null
            : await WaitAsync(c => outcomes.GroupUntilAsync(accepted.Id, g => g.Children.All(child => IsOver(child.State, Verifies(child), until)), c), ct).ConfigureAwait(false);
        if (group is null && !commands.GetGroup(accepted.Id).TryGetValue(out group, out error))
        {
            return error;
        }

        ScriptCommandResult[] results =
        [
            .. group.Children.Select(child =>
            {
                var command = child.CommandId is { } id && commands.Get(id).TryGetValue(out var known, out _) ? known : null;
                return ResultOf(call, child.Target, request.Path, child.CommandId, command, child.State, child.Refusal, until);
            }),
        ];
        return ScriptJson.Write(new ScriptCommandGroupResult(results.Length, results.Count(r => r.Succeeded), results.Count(r => r is { Succeeded: false, Outcome: not null }), results));
    }

    private static Result<CommandRequest> Request(ScriptCall call, CommandTargetSpec target)
    {
        if (!CommandPath.Parse(call.Arguments[1].GetString()).TryGetValue(out var path, out _))
        {
            return SiteNames.NotFound(call.Arguments[1].GetString()!);
        }

        var options = call.Argument(3);
        var script = ScriptId.From(call.Call.ScriptId);
        return new CommandRequest(
            target, path,
            call.Argument(2)?.Clone() ?? default, // it outlives the call
            new CommandIssuer.Script(script, call.Identity.UserId, call.Call.Run?.Id),
            Text(options, "reason"), null,
            "script:" + Guid.CreateVersion7().ToString("N"), // one for the call: however often the node asks, it is one command
            Text(options, "priority") == "background" ? CommandPriority.Background : null,
            null, null, new RecordCorrelation(Script: call.Cause));
    }

    private static string? Text(JsonElement? options, string member) => options is { } o && o.TryGetProperty(member, out var value) ? value.GetString() : null;

    private static Wait Until(ScriptCall call) => Text(call.Argument(3), "await") switch
    {
        "accepted" => Wait.Accepted,
        "verified" => Wait.Verified,
        _ => Wait.Completed,
    };

    /// <summary>
    /// Asks the command service until it answers, always with the same key. When the time is over, or this node may not act for scripts any more, the script
    /// is told whether anything can have happened.
    /// </summary>
    private async Task<Result<CommandAccepted>> AskAsync(CommandRequest request, CancellationToken ct)
    {
        using var over = new CancellationTokenSource(AsksFor, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, over.Token);
        var mayBe = false;
        var last = PipelineErrors.OperationNotTaken();
        try
        {
            while (true)
            {
                try
                {
                    var answer = await commands.RequestAsync(request, both.Token).ConfigureAwait(false);
                    if (answer.IsSuccess)
                    {
                        return answer;
                    }

                    last = answer.Error;
                }
                catch (PipelineException ex)
                {
                    last = ex.Error;
                }
                catch (OperationCanceledException)
                {
                    mayBe = true;
                    throw;
                }

                if (!last.Code.Value.StartsWith("pipeline.", StringComparison.Ordinal) && last.Code.Value != PipelineErrors.FencedOutCode)
                {
                    // After an attempt that may have got through, a refusal says nothing about that one.
                    return mayBe ? Error.Unavailable(ScriptErrors.ApiNotConfirmed) : Named(last);
                }

                mayBe |= last.Code.Value is not (PipelineErrors.OperationNotTakenCode or PipelineErrors.OperationNotYetCode);
                await Task.Delay(_retry, time, both.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return mayBe ? Error.Unavailable(ScriptErrors.ApiNotConfirmed) : last;
        }
    }

    /// <summary>The error in the words of scripts: the permission that is missing, and the device by its name.</summary>
    private Error Named(Error error)
    {
        var named = error.Args.TryGetValue("deviceId", out var value) && value is Guid id && registry.GetDevice(DeviceId.From(id)).TryGetValue(out var device, out _)
            ? error.WithArg("device", SiteNames.NameOf(device)) : error;
        return named.Code.Value == "common.forbidden" ? Error.Create(named.Kind, ScriptErrors.ApiForbidden, [.. named.Args.Select(a => (a.Key, a.Value))]) : named;
    }

    /// <summary>Waits at most <see cref="WaitsFor"/>.</summary>
    /// <returns>What it waited for; <see langword="null"/>: it goes on.</returns>
    private async Task<T?> WaitAsync<T>(Func<CancellationToken, Task<T>> until, CancellationToken ct)
        where T : class
    {
        using var over = new CancellationTokenSource(WaitsFor, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, over.Token);
        try
        {
            return await until(both.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (over.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Whether a command that succeeded is looked at afterwards: only its own record says so.</summary>
    private bool Verifies(CommandGroupChild child) => child.CommandId is { } id && commands.Get(id).TryGetValue(out var command, out _) && command.Verification is not null;

    /// <summary>Whether there is nothing to wait for. Nobody knows when a second person decides, so that is not waited for.</summary>
    private static bool IsOver(CommandState state, bool verifies, Wait until) => state switch
    {
        CommandState.Requested or CommandState.Queued or CommandState.Dispatched => false,
        CommandState.Succeeded => until != Wait.Verified || !verifies,
        _ => true,
    };

    private ScriptCommandResult ResultOf(
        ScriptCall call, DeviceId device, CommandPath path, CommandId? id, Command? command, CommandState state, string? refusal, Wait until)
    {
        var did = state is CommandState.Succeeded or CommandState.Verified or CommandState.Unverified;
        var open = until == Wait.Accepted ? state is not CommandState.Rejected : !IsOver(state, command?.Verification is not null, until) || state == CommandState.AwaitingApproval;
        CommandState? outcome = open ? null
            : state == CommandState.Unverified && until == Wait.Verified ? state
            : did ? CommandState.Succeeded : state;
        var succeeded = until == Wait.Accepted ? state is not (CommandState.Rejected or CommandState.AwaitingApproval or CommandState.Requested) : outcome == CommandState.Succeeded;
        return new ScriptCommandResult(id?.Value, Describe(device), path.Value, succeeded, outcome, state == CommandState.AwaitingApproval, succeeded || open ? null : ErrorOf(call, command, refusal));
    }

    private ScriptCommandError? ErrorOf(ScriptCall call, Command? command, string? refusal)
    {
        const string Key = "errors.";
        var failure = command?.Failure;
        var code = failure is null ? refusal : failure.MessageKey.StartsWith(Key, StringComparison.Ordinal) ? failure.MessageKey[Key.Length..] : failure.MessageKey;
        code = code == "common.forbidden" ? ScriptErrors.ApiForbidden : code;
        var args = failure?.Args.ToDictionary(a => a.Key, a => (object?)a.Value, StringComparer.Ordinal) ?? [];
        return code is null ? null : new ScriptCommandError(code, texts.Of(code, args, call.Identity.Language));
    }

    private ScriptEntity Describe(DeviceId id) => registry.GetDevice(id).TryGetValue(out var device, out _)
        ? new ScriptEntity("device", id.Value.ToString("D"), SiteNames.NameOf(device), device.Type.Id.Value, device.LocationId.Value)
        : new ScriptEntity("device", id.Value.ToString("D"), string.Empty, string.Empty, null);

    private enum Wait
    {
        Accepted,
        Completed,
        Verified,
    }
}
