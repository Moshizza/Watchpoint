using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>What is wrong with the automations a rule starts, and whether whoever saves it needs a fresh proof.</summary>
/// <param name="Problems">The problems, with the path in the rule.</param>
/// <param name="NeedsProof">Whether they do.</param>
internal sealed record RuleAutomationsVerdict(IReadOnlyList<FieldError> Problems, bool NeedsProof);

/// <summary>
/// The automations that rules and procedures name (spec ALM §14): a rule must not be a way around the checks of their publish. Asked when somebody saves or publishes
/// one, also when the rule is off, because an override can switch it on.
/// </summary>
/// <param name="automations">The automations; <see langword="null"/>: no AUT module, and nothing is checked.</param>
internal sealed class RuleAutomations(IAlarmAutomations? automations)
{
    /// <summary>Looks at a rule.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="user">Who saves it; <see langword="null"/>: nobody known, who may start nothing.</param>
    /// <param name="draft">The draft it belongs to.</param>
    /// <returns>The verdict.</returns>
    public RuleAutomationsVerdict Check(AlarmRule rule, UserId? user, IDraftView? draft = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        List<FieldError> errors = [];
        var needsProof = false;
        for (var i = 0; automations is not null && i < rule.Actions.Count; i++)
        {
            // What cannot be read is refused by the compiler of the rule, with the others of its kind.
            if (rule.Actions[i] is not { Kind: AlarmActionKind.Automation } action || AlarmActionParameters.ParseAutomation(action.Parameters, out var start) is not null)
            {
                continue;
            }

            var at = $"/actions/{i}/parameters";
            if (automations.Check(start.Automation, start.Parameters, byHand: false, draft) is { IsSuccess: false } refused)
            {
                errors.AddRange(At(refused.Error, at, "/automationId"));
            }
            else if (user is not { } who || !automations.May(who, start.Automation, draft))
            {
                errors.Add(FieldError.Create(at + "/automationId", ErrorCode.FromTrusted(AlarmErrors.ActionAutomationForbidden)));
            }

            needsProof |= automations.NeedsProof(start.Automation, draft);
        }

        return new RuleAutomationsVerdict(errors, needsProof);
    }

    /// <summary>Whether the automations of a procedure can be started by hand. Whether an operator may, and with a proof, is asked when they do.</summary>
    /// <param name="procedure">The procedure.</param>
    /// <param name="draft">The draft it belongs to.</param>
    /// <returns>The problems, with the path in the procedure.</returns>
    public IReadOnlyList<FieldError> Check(Procedure procedure, IDraftView? draft = null)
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
                else if (automations.Check(AutomationId.From(id), p.TryGetProperty("parameters", out var given) ? given : null, byHand: true, draft) is { IsSuccess: false } refused)
                {
                    errors.AddRange(At(refused.Error, at, "/automation"));
                }
            }
        }

        return errors;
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
            request.Rule.Key, request.Action.On, request.Index, request.At, request.Cause) { Script = request.Script }, ct).ConfigureAwait(false);
    }
}
