using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>
/// The automations that rules and procedures name (spec ALM §14): a rule must not be a way around the checks of their publish. Asked when somebody saves one, also when
/// the rule is off, because an override can switch it on.
/// </summary>
/// <param name="automations">The automations; <see langword="null"/>: no AUT module, and nothing is checked.</param>
/// <param name="proofs">Uses up proofs.</param>
/// <param name="time">The clock.</param>
internal sealed class RuleAutomations(IAlarmAutomations? automations, IStepUpProofs? proofs, TimeProvider time)
{
    /// <summary>The header of the proof (IDN §10): the body is the rule itself.</summary>
    public const string ProofHeader = "X-Watchpoint-Step-Up";

    /// <summary>Whether somebody may save a rule with these actions.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="user">Who saves it.</param>
    /// <param name="session">Their session.</param>
    /// <param name="proof">Their proof, if they gave one.</param>
    /// <returns>Success, or why not.</returns>
    public Result Check(AlarmRule rule, UserId user, SessionId session, string? proof)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (automations is null)
        {
            return Result.Success();
        }

        List<FieldError> errors = [];
        var needsProof = false;
        for (var i = 0; i < rule.Actions.Count; i++)
        {
            // What cannot be read is refused by the compiler of the rule, with the others of its kind.
            if (rule.Actions[i] is not { Kind: AlarmActionKind.Automation } action || AlarmActionParameters.ParseAutomation(action.Parameters, out var start) is not null)
            {
                continue;
            }

            var at = $"/actions/{i}/parameters";
            if (automations.Check(start.Automation, start.Parameters, byHand: false) is { IsSuccess: false } refused)
            {
                errors.AddRange(At(refused.Error, at, "/automationId"));
            }
            else if (!automations.May(user, start.Automation))
            {
                return Result.Failure(Error.Forbidden(AlarmErrors.ActionAutomationForbidden, ("action", i)));
            }

            needsProof |= automations.NeedsProof(start.Automation);
        }

        return errors.Count > 0 ? Result.Failure(CommonErrors.ValidationFailed(errors))
            : needsProof && proofs is not null ? proofs.Consume(proof, session, time.GetUtcNow())
            : Result.Success();
    }

    /// <summary>Whether the automations of a procedure can be started by hand. Whether an operator may, and with a proof, is asked when they do.</summary>
    /// <param name="procedure">The procedure.</param>
    /// <returns>Success, or why not.</returns>
    public Result Check(Procedure procedure)
    {
        ArgumentNullException.ThrowIfNull(procedure);
        List<FieldError> errors = [];
        for (var i = 0; automations is not null && i < procedure.Steps.Count; i++)
        {
            if (procedure.Steps[i] is { Kind: ProcedureStepKind.Action, Parameters: { ValueKind: JsonValueKind.Object } p } && p.TryGetProperty("automation", out var named))
            {
                var at = $"/steps/{i}/parameters";
                if (named.ValueKind != JsonValueKind.String || !Guid.TryParse(named.GetString(), out var id))
                {
                    errors.Add(CommonErrors.InvalidFormatAt(at + "/automation", "uuid"));
                }
                else if (automations.Check(AutomationId.From(id), p.TryGetProperty("parameters", out var given) ? given : null, byHand: true) is { IsSuccess: false } refused)
                {
                    errors.AddRange(At(refused.Error, at, "/automation"));
                }
            }
        }

        return errors.Count > 0 ? Result.Failure(CommonErrors.ValidationFailed(errors)) : Result.Success();
    }

    private static IEnumerable<FieldError> At(Error error, string path, string field) => error.FieldErrors.Count > 0
        ? error.FieldErrors.Select(f => f with { Path = path + f.Path })
        : [FieldError.Create(path + field, error.Code, [.. error.Args.Select(a => (a.Key, a.Value))])];
}

/// <summary><c>Automation</c> actions (spec ALM §14): asks AUT for a run under the action identity. Whether it runs is in the list of runs.</summary>
/// <param name="identity">The action identity.</param>
/// <param name="resolve">Resolves AUT when first needed: it depends on the pipeline, whose subscribers include the alarm runtime.</param>
internal sealed class AutomationActionHandler(IAlarmActionIdentity identity, Func<IAlarmAutomations?> resolve) : IAlarmActionHandler
{
    private readonly Lazy<IAlarmAutomations?> _automations = new(resolve);

    /// <inheritdoc />
    public AlarmActionKind Kind => AlarmActionKind.Automation;

    /// <inheritdoc />
    public bool Available => identity.Available && _automations.Value is not null;

    /// <inheritdoc />
    public async Task<Result> ExecuteAsync(AlarmActionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (AlarmActionParameters.ParseAutomation(request.Action.Parameters, out var start) is { } invalid)
        {
            return CommandActionHandler.Invalid(invalid);
        }

        return await _automations.Value!.StartAsync(new AlarmAutomationStart(start.Automation, start.Parameters, await identity.GetAsync(ct).ConfigureAwait(false), request.Alarm.Id,
            request.Rule.Key, request.Action.On, request.Index, request.At, request.Cause), ct).ConfigureAwait(false);
    }
}
