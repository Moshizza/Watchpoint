using System.Text.Json;
using Watchpoint.Audit.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.History;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Commands.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Automations.Internal.Control;

/// <summary>Who asks for something.</summary>
/// <param name="User">The user.</param>
/// <param name="Session">Their session, for a step-up proof.</param>
/// <param name="Client">What they work with.</param>
/// <param name="Workstation">Their workstation, when it is known for certain.</param>
internal sealed record Caller(UserId User, SessionId Session, ClientKind Client, string? Workstation = null);

/// <summary>A start by hand as the client asks for it.</summary>
/// <param name="Parameters">The values, by name.</param>
/// <param name="StepUpToken">A fresh proof, when the automation needs one.</param>
/// <param name="ClientKey">What the client calls this start: asked for twice, it runs once.</param>
internal sealed record StartByHand(JsonElement? Parameters, string? StepUpToken, string? ClientKey);

/// <summary>
/// Starts automations by hand and ends runs (spec AUT §6, §7.6). Any node takes the request and writes it to <c>WP_AUT</c>; the node that runs the automations decides,
/// by the rules every start has (§7.2).
/// </summary>
/// <param name="catalog">The automations.</param>
/// <param name="runs">The runs.</param>
/// <param name="journal">Their log.</param>
/// <param name="history">The runs that ended.</param>
/// <param name="identities">Whether a start needs a proof.</param>
/// <param name="proofs">Uses up the proofs.</param>
/// <param name="rights">The rights.</param>
/// <param name="names">The names of the users.</param>
/// <param name="time">The clock.</param>
/// <param name="audit">The audit trail.</param>
internal sealed class AutomationControl(AutomationCatalog catalog, RunStore runs, RunJournal journal, IRunHistoryStore history, IdentityCheck identities, IStepUpProofs proofs,
    IRightsEvaluator rights, IUserNames names, TimeProvider time, IAuditSink? audit = null)
{
    /// <summary>The longest text a parameter can have.</summary>
    public const int MaxText = 1000;

    /// <summary>The longest key a client can give a start.</summary>
    public const int MaxClientKey = 64;

    private static readonly TimeSpan _answerWithin = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _rowWithin = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan _rowPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Whether a user may do something with an automation: they need the right for its whole place, or for the whole site when it has none or is gone. A right on
    /// some devices of the place is not enough, because the automation reaches others too.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="permission">The permission.</param>
    /// <param name="automation">The automation; <see langword="null"/>: one that is gone.</param>
    /// <returns>Whether they may.</returns>
    public bool May(UserId user, string permission, LiveAutomation? automation) => rights.Authorize(user, PermissionCode.FromTrusted(permission),
        automation?.Automation?.Location is { } place ? new AuthorizationTarget.WholeLocation(place) : new AuthorizationTarget.System(), time.GetUtcNow()).Allowed;

    /// <summary>Whether somebody who starts an automation by hand needs a fresh proof, as whoever published it did (spec AUT §5.1).</summary>
    /// <param name="automation">The automation.</param>
    /// <returns>Whether they do.</returns>
    public bool NeedsProof(Automation automation) => identities.Check(automation, null).StepUp;

    /// <summary>Starts an automation.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="start">What the client gave.</param>
    /// <param name="caller">Who starts it.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The run it asks for: whether it runs is decided a moment later.</returns>
    public async Task<Result<AutomationRunId>> StartAsync(AutomationId id, StartByHand start, Caller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(caller);
        var live = catalog.All.GetValueOrDefault(id);
        if (live is null || !May(caller.User, AutomationPermissions.Run, live))
        {
            return live is not null && May(caller.User, AutomationPermissions.View, live)
                ? CommonErrors.Forbidden(PermissionCode.FromTrusted(AutomationPermissions.Run))
                : Error.NotFound(AutomationErrors.AutomationNotFound, ("id", id.Value));
        }

        if (live.Automation is not { Trigger: Trigger.Manual manual } automation)
        {
            return live.Automation is null ? Error.Conflict(AutomationErrors.StartCannotRun) : Error.Conflict(AutomationErrors.StartNotManual);
        }

        // One that is off was published without the checks of its rights and without a proof (§5.1): starting it must not be a way around them.
        if (!automation.Enabled)
        {
            return Error.Conflict(AutomationErrors.StartDisabled);
        }

        if (live.Compiled is null)
        {
            return Error.Conflict(AutomationErrors.StartCannotRun);
        }

        List<FieldError> errors = [];
        var trigger = Values(manual, start.Parameters, errors);
        if (start.ClientKey is { Length: 0 or > MaxClientKey })
        {
            errors.Add(CommonErrors.TooLongAt("/clientKey", MaxClientKey));
        }

        if (errors.Count > 0)
        {
            return CommonErrors.ValidationFailed(errors);
        }

        return await WithinAsync<AutomationRunId>(async token =>
        {
            await journal.CatchUpAsync(token).ConfigureAwait(false);
            if (Known() is { } known)
            {
                // The client asks again because it had no answer: its proof is used up already.
                return known;
            }

            var now = time.UtcNowMs();
            if (NeedsProof(automation) && proofs.Consume(start.StepUpToken, caller.Session, now) is { IsSuccess: false } unproven)
            {
                return unproven.Error;
            }

            trigger["time"] = WpValue.Timestamp(now.ToUniversalTime());
            trigger["user"] = WpValue.String(names.NameOf(caller.User) ?? caller.User.Value.ToString("D"));
            var run = AutomationRunId.From(Guid.CreateVersion7(now));
            await journal.AskAsync(run, new StartRequestedBody(id, live.Version, now, trigger, By: caller.User, ClientKey: start.ClientKey), token).ConfigureAwait(false);
            if (Known() is { } first && first != run)
            {
                // Asked for on two nodes at once: the log has decided which one counts.
                return first;
            }

            await AuditAsync("automations.started", id, run, caller, ct).ConfigureAwait(false);
            return run;
        }, ct).ConfigureAwait(false);

        AutomationRunId? Known() => start.ClientKey is { } key ? runs.AskedAs(caller.User, id, key) : null;
    }

    /// <summary>Ends a run, or a start that waits. What the run sent already is not taken back.</summary>
    /// <param name="run">The run.</param>
    /// <param name="caller">Who ends it.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success: the run ends a moment later.</returns>
    public Task<Result> CancelAsync(AutomationRunId run, Caller caller, CancellationToken ct) => ChangeAsync(run, caller, "automations.cancelled", async (id, token) =>
    {
        if (runs.IsCancelled(run))
        {
            return false;
        }

        await journal.AppendAsync(AutomationRecords.CancelRequested, new CancelRequestedBody(run, caller.User), id, run, token).ConfigureAwait(false);
        return true;
    }, ct);

    /// <summary>Holds a run: the steps under way come to their end, no other begins.</summary>
    /// <param name="run">The run.</param>
    /// <param name="caller">Who holds it.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, also when somebody holds it already.</returns>
    public Task<Result> HoldAsync(AutomationRunId run, Caller caller, CancellationToken ct) => ChangeAsync(run, caller, "automations.held", async (id, token) =>
    {
        if (runs.Find(run) is not { } open)
        {
            return Error.Conflict(AutomationErrors.RunNotRunning);
        }

        if (open.Holds?.Any(h => h.By is not null) == true)
        {
            return false;
        }

        await journal.AppendAsync(AutomationRecords.RunHeld, new RunHeldBody(run, caller.User), id, run, token).ConfigureAwait(false);
        return true;
    }, ct);

    /// <summary>Lets a run go on that somebody held. Maintenance that holds it as well still does.</summary>
    /// <param name="run">The run.</param>
    /// <param name="caller">Who resumes it.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, also when nobody holds it.</returns>
    public Task<Result> ResumeAsync(AutomationRunId run, Caller caller, CancellationToken ct) => ChangeAsync(run, caller, "automations.resumed", async (id, token) =>
    {
        if (runs.Find(run) is not { } open)
        {
            return Error.Conflict(AutomationErrors.RunNotRunning);
        }

        if (open.Holds?.Any(h => h.By is not null) != true)
        {
            return false;
        }

        await journal.AppendAsync(AutomationRecords.RunResumed, new RunResumedBody(run, caller.User), id, run, token).ConfigureAwait(false);
        return true;
    }, ct);

    /// <summary>Changes a run that has not ended, for somebody who may control it.</summary>
    /// <param name="run">The run.</param>
    /// <param name="caller">Who.</param>
    /// <param name="action">What the audit calls it.</param>
    /// <param name="change">Writes the change; false: it is so already.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task<Result> ChangeAsync(AutomationRunId run, Caller caller, string action, Func<AutomationId, CancellationToken, Task<Result<bool>>> change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var done = await WithinAsync<bool>(async token =>
        {
            await journal.CatchUpAsync(token).ConfigureAwait(false);
            var automation = runs.Unfinished(run);
            if ((automation ?? await EndedAsync(run, token).ConfigureAwait(false)) is not { } id)
            {
                return Error.NotFound(AutomationErrors.RunNotFound, ("id", run.Value));
            }

            var live = catalog.All.GetValueOrDefault(id);
            if (!May(caller.User, AutomationPermissions.Control, live))
            {
                return May(caller.User, AutomationPermissions.View, live)
                    ? CommonErrors.Forbidden(PermissionCode.FromTrusted(AutomationPermissions.Control))
                    : Error.NotFound(AutomationErrors.RunNotFound, ("id", run.Value));
            }

            if (automation is null)
            {
                return Error.Conflict(AutomationErrors.RunNotRunning);
            }

            var changed = await change(id, token).ConfigureAwait(false);
            if (changed.TryGetValue(out var written, out _) && written)
            {
                await AuditAsync(action, id, run, caller, ct).ConfigureAwait(false);
            }

            return changed;
        }, ct).ConfigureAwait(false);
        return done.TryGetValue(out _, out var error) ? Result.Success() : error;
    }

    /// <summary>Finds a run, also one that is so new, or ended so fast, that the database does not have it yet.</summary>
    /// <param name="run">The run.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The run with its steps, or <see langword="null"/>.</returns>
    public async Task<(RunRow Run, IReadOnlyList<RunStepRow> Steps)?> FindAsync(AutomationRunId run, CancellationToken ct)
    {
        if (await history.FindAsync(run.Value, ct).ConfigureAwait(false) is { } known)
        {
            return known;
        }

        // Asked for on another node a moment ago: this one reads the log up to its end.
        var found = await WithinAsync<bool>(async token =>
        {
            await journal.CatchUpAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        if (Fresh(run) is { } fresh)
        {
            return (fresh, []);
        }

        // It ended already: its row is on the way.
        for (var until = time.GetUtcNow() + _rowWithin; found.IsSuccess && runs.Knows(run) && time.GetUtcNow() < until;)
        {
            await Task.Delay(_rowPoll, time, ct).ConfigureAwait(false);
            if (await history.FindAsync(run.Value, ct).ConfigureAwait(false) is { } row)
            {
                return row;
            }
        }

        return null;
    }

    private RunRow? Fresh(AutomationRunId run)
    {
        RunRow Row(RunStage stage, RunStart start) =>
            new() { Id = run.Value, AutomationId = start.Automation.Value, Version = start.Version, Status = stage, RequestedAt = start.RequestedAt };

        return runs.Find(run) is { } open
            ? new RunRow { Id = run.Value, AutomationId = open.Automation.Value, Version = open.Version, Status = open.IsHeld ? RunStage.Held : RunStage.Running, RequestedAt = open.RequestedAt, StartedAt = open.StartedAt }
            : runs.Queued().FirstOrDefault(q => q.Run == run) is { } queued ? Row(RunStage.Queued, queued)
            : runs.Asked().FirstOrDefault(a => a.Run == run) is { } asked ? Row(RunStage.Requested, asked)
            : null;
    }

    private async Task<AutomationId?> EndedAsync(AutomationRunId run, CancellationToken ct) =>
        await FindAsync(run, ct).ConfigureAwait(false) is { Run.AutomationId: var id } ? AutomationId.From(id) : null;

    /// <summary>The engine waits for a log that is away as long as it takes; a person does not.</summary>
    /// <typeparam name="T">What it gives.</typeparam>
    /// <param name="work">The work.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What the work gives, or that the log did not answer.</returns>
    internal async Task<Result<T>> WithinAsync<T>(Func<CancellationToken, Task<Result<T>>> work, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(_answerWithin, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await work(either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return PipelineErrors.LogUnavailable("The log of the automations did not answer in time.");
        }
        catch (PipelineException ex)
        {
            return ex.Error;
        }
    }

    /// <summary>The audit says who started or ended which run; the values are not in it, because it is never erased and they can be personal.</summary>
    /// <param name="action">What was done.</param>
    /// <param name="automation">The automation.</param>
    /// <param name="run">The run.</param>
    /// <param name="caller">Who.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="step">The number of the step, when it is about one.</param>
    /// <param name="answer">The answer, when it is none that a person wrote.</param>
    /// <returns>A task.</returns>
    internal ValueTask AuditAsync(string action, AutomationId automation, AutomationRunId run, Caller caller, CancellationToken ct, int? step = null, string? answer = null) => audit is null ? ValueTask.CompletedTask
        : audit.WriteAsync(new AuditRecord(new AuditAction(action), AuditOutcome.Success,
            AuditActor.User(caller.User.Value, names.NameOf(caller.User) ?? caller.User.Value.ToString("D"), Enum.Parse<AuditClientKind>(caller.Client.ToString()), caller.Workstation),
            [new AuditObjectRef("automations.automation", automation.Value)], null, JsonSerializer.SerializeToElement(Detail(run, step, answer)), CorrelationId: run.Value), ct);

    private static Dictionary<string, object> Detail(AutomationRunId run, int? step, string? answer)
    {
        Dictionary<string, object> detail = new(StringComparer.Ordinal) { ["run"] = run.Value };
        if (step is { } number)
        {
            detail["step"] = number;
        }

        if (answer is not null)
        {
            detail["answer"] = answer;
        }

        return detail;
    }

    /// <summary>The values of <c>trigger</c> from what the client gave, each checked against its declaration.</summary>
    private static Dictionary<string, WpValue> Values(Trigger.Manual manual, JsonElement? given, List<FieldError> errors)
    {
        Dictionary<string, WpValue> values = new(StringComparer.Ordinal);
        Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal);
        if (given is { ValueKind: JsonValueKind.Object } body)
        {
            foreach (var field in body.EnumerateObject())
            {
                fields[field.Name] = field.Value;
            }
        }
        else if (given is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            errors.Add(CommonErrors.InvalidFormatAt("/parameters", "object"));
            return values;
        }

        foreach (var parameter in manual.Parameters)
        {
            var path = "/parameters/" + parameter.Name;
            if (!fields.Remove(parameter.Name, out var field) || field.ValueKind == JsonValueKind.Null)
            {
                if (parameter.Required)
                {
                    errors.Add(CommonErrors.RequiredAt(path));
                }

                continue;
            }

            if (field is { ValueKind: JsonValueKind.String } && field.GetString()!.Length > MaxText)
            {
                errors.Add(CommonErrors.TooLongAt(path, MaxText));
            }
            else if (ValueOf(parameter.Type.Kind, field) is { } value)
            {
                values["parameters." + parameter.Name] = value;
            }
            else
            {
                errors.Add(CommonErrors.InvalidFormatAt(path, NameOf(parameter.Type)));
            }
        }

        errors.AddRange(fields.Keys.Select(name => CommonErrors.NotAllowedAt("/parameters", [.. manual.Parameters.Select(p => p.Name)])).Take(1));
        return values;
    }

    /// <summary>The name of a type as documents write it.</summary>
    /// <param name="type">The type.</param>
    /// <returns>The name.</returns>
    internal static string NameOf(ExprType type) => JsonNamingPolicy.CamelCase.ConvertName(type.Kind.ToString());

    private static WpValue? ValueOf(ExprTypeKind type, JsonElement field) => (type, field.ValueKind) switch
    {
        (ExprTypeKind.Bool, JsonValueKind.True or JsonValueKind.False) => WpValue.Bool(field.GetBoolean()),
        (ExprTypeKind.Int, JsonValueKind.Number) when field.TryGetInt64(out var number) => WpValue.Int(number),
        (ExprTypeKind.Decimal, JsonValueKind.Number) when field.TryGetDecimal(out var number) => WpValue.Decimal(number),
        (ExprTypeKind.String, JsonValueKind.String) => WpValue.String(field.GetString()!),
        _ => null,
    };
}
