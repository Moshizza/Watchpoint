namespace Watchpoint.Alarms.Contracts;

/// <summary>Problem and error codes of the alarms module (spec ALM §16). Rule problems are data: code, arguments and the JSON pointer of the field.</summary>
public static class AlarmErrors
{
    /// <summary>The scope selects nothing.</summary>
    public const string RuleScopeEmpty = "alarms.rule.scope_empty";

    /// <summary>The key does not match <c>^[a-z][a-zA-Z0-9.-]{1,99}$</c>.</summary>
    public const string RuleKeyInvalid = "alarms.rule.key_invalid";

    /// <summary>Another rule has the key.</summary>
    public const string RuleKeyDuplicate = "alarms.rule.key_duplicate";

    /// <summary>The priority is not between 1 and 1000.</summary>
    public const string RulePriorityRange = "alarms.rule.priority_range";

    /// <summary>A delay is not between 0 and 24 h.</summary>
    public const string RuleDelayRange = "alarms.rule.delay_range";

    /// <summary>An event kind does not exist.</summary>
    public const string RuleEventKindUnknown = "alarms.rule.event_kind_unknown";

    /// <summary>A calendar does not exist.</summary>
    public const string RuleCalendarUnknown = "alarms.rule.calendar_unknown";

    /// <summary>A stored rule runs without the device types that lack members it names.</summary>
    public const string RuleTypesLeftOut = "alarms.rule.types_left_out";

    /// <summary>A stored expression uses an attribute in a way that does not fit its type (EXP §4.5): the rule goes on as before, and only an expression that changes is refused.</summary>
    public const string RuleAttributesUnchecked = "alarms.rule.attributes_unchecked";

    /// <summary>The procedure does not exist.</summary>
    public const string RuleProcedureUnknown = "alarms.rule.procedure_unknown";

    /// <summary>The count of a count trigger is not between 2 and 1000, or its window is not positive.</summary>
    public const string RuleCountRange = "alarms.rule.count_range";

    /// <summary>A sequence has fewer than 2 or more than 5 steps, or a window that is not positive.</summary>
    public const string RuleStepsRange = "alarms.rule.steps_range";

    /// <summary>A sequence has more than one absent step, or an absent step first.</summary>
    public const string RuleAbsentPosition = "alarms.rule.absent_position";

    /// <summary>The escalation steps are not ordered by delay.</summary>
    public const string RuleEscalationOrder = "alarms.rule.escalation_order";

    /// <summary>An escalation step is invalid: negative delay, priority out of 1–1000, or a repeated-count step without a threshold of 2–1000.</summary>
    public const string RuleEscalationInvalid = "alarms.rule.escalation_invalid";

    /// <summary>An expression does not compile (arguments: the diagnostic <c>code</c> and its position).</summary>
    public const string RuleExpressionInvalid = "alarms.rule.expression_invalid";

    /// <summary>A condition is not a boolean expression.</summary>
    public const string RuleConditionNotBool = "alarms.rule.condition_not_bool";

    /// <summary>A trigger has no event kind, or a health trigger matches nothing.</summary>
    public const string RuleTriggerEmpty = "alarms.rule.trigger_empty";

    /// <summary>The rule does not exist (argument <c>id</c>).</summary>
    public const string RuleNotFound = "alarms.rule.not_found";

    /// <summary>The rule has problems (one field error per problem).</summary>
    public const string RuleInvalid = "alarms.rule.invalid";

    /// <summary>The override does not exist (argument <c>id</c>).</summary>
    public const string OverrideNotFound = "alarms.override.not_found";

    /// <summary>The alarm does not exist (argument <c>id</c>).</summary>
    public const string NotFound = "alarms.not_found";

    /// <summary>The alarm is already acknowledged (arguments <c>by</c>, <c>at</c>).</summary>
    public const string AlreadyAcknowledged = "alarms.already_acknowledged";

    /// <summary>The action does not apply in the state of the alarm (arguments <c>state</c>).</summary>
    public const string InvalidState = "alarms.not_open";

    /// <summary>The alarm needs a report to be closed.</summary>
    public const string CloseReportRequired = "alarms.close.report_required";

    /// <summary>The condition still holds and the rule does not allow closing then.</summary>
    public const string CloseWhileActive = "alarms.close.condition_active";

    /// <summary>The shelving is longer than allowed (argument <c>max</c>).</summary>
    public const string ShelveTooLong = "alarms.shelve.too_long";

    /// <summary>The shelving duration is not positive.</summary>
    public const string ShelveDuration = "alarms.shelve.duration_invalid";

    /// <summary>The comment is empty or longer than 2,000 characters.</summary>
    public const string CommentLength = "alarms.comment.length";

    /// <summary>A comment names more than 10 files (argument <c>max</c>).</summary>
    public const string AttachmentsTooMany = "alarms.comment.attachments_too_many";

    /// <summary>A file of a comment, or the photo of a step, was not sent by the same person for the same alarm, or is not there.</summary>
    public const string AttachmentInvalid = "alarms.comment.attachment_invalid";

    /// <summary>The person has sent as many files for the alarm as may wait for a comment or an answer (argument <c>max</c>).</summary>
    public const string AttachmentsWaiting = "alarms.attachment.too_many_waiting";

    /// <summary>A transfer needs exactly one of a user and a group.</summary>
    public const string TransferTarget = "alarms.transfer.target_invalid";

    /// <summary>The user, or every member of the group, an alarm is transferred to may not see it.</summary>
    public const string TransferTargetCannotSee = "alarms.transfer.target_cannot_see";

    /// <summary>A batch has more than 500 alarms.</summary>
    public const string BatchTooLarge = "alarms.batch.too_large";

    /// <summary>The actor may not do this (argument <c>permission</c>).</summary>
    public const string Forbidden = "alarms.forbidden";

    /// <summary>Closing is refused while mandatory reachable procedure steps are unanswered (argument <c>steps</c>: their ids, comma-separated).</summary>
    public const string ProcedureIncomplete = "alarms.procedure.incomplete";

    /// <summary>The step is not in the alarm's procedure (or the alarm has none).</summary>
    public const string ProcedureStepUnknown = "alarms.procedure.step_unknown";

    /// <summary>The answer does not fit the step's kind (argument <c>expected</c>).</summary>
    public const string ProcedureAnswerInvalid = "alarms.procedure.answer_invalid";

    /// <summary>The procedure does not exist.</summary>
    public const string ProcedureNotFound = "alarms.procedure.not_found";

    /// <summary>The procedure document is invalid (one field error per problem, codes below).</summary>
    public const string ProcedureInvalid = "alarms.procedure.invalid";

    /// <summary>A procedure needs a name and 1–100 steps.</summary>
    public const string ProcedureStepsRange = "alarms.procedure.steps_range";

    /// <summary>A step id does not match <c>^[a-z0-9-]{1,32}$</c>.</summary>
    public const string ProcedureStepIdInvalid = "alarms.procedure.step_id_invalid";

    /// <summary>Two steps have the same id.</summary>
    public const string ProcedureStepIdDuplicate = "alarms.procedure.step_id_duplicate";

    /// <summary>A branch goes to a step that does not exist.</summary>
    public const string ProcedureBranchUnknown = "alarms.procedure.branch_unknown";

    /// <summary>A branch goes back to its own step or an earlier one (a cycle).</summary>
    public const string ProcedureBranchCycle = "alarms.procedure.branch_cycle";

    /// <summary>The parameters do not fit the step's kind (argument <c>expected</c>).</summary>
    public const string ProcedureParametersInvalid = "alarms.procedure.parameters_invalid";

    /// <summary>The procedure is used by rules or overrides and cannot be deleted (argument <c>rules</c>).</summary>
    public const string ProcedureInUse = "alarms.procedure.in_use";

    /// <summary>The title key is not a translation key, or a title argument is not a camelCase name (at most 10).</summary>
    public const string RuleTitleInvalid = "alarms.rule.title_invalid";

    /// <summary>An override is invalid (one field error per problem).</summary>
    public const string OverrideInvalid = "alarms.override.invalid";

    /// <summary>An override applies to nothing, or to more than devices, locations and tags.</summary>
    public const string OverrideScopeInvalid = "alarms.override.scope_invalid";

    /// <summary>The parameters of an action do not match its kind (spec ALM §14); the field error names the parameter.</summary>
    public const string RuleActionInvalid = "alarms.rule.action_invalid";

    /// <summary>An action targets the source of an alarm that has none (a system alarm).</summary>
    public const string ActionNoSource = "alarms.action.no_source";

    /// <summary>An action on the linked cameras of an alarm whose source has none (argument <c>alarm</c>).</summary>
    public const string ActionNoCamera = "alarms.action.no_camera";

    /// <summary>Whoever saves a rule may not start the automation an action of it starts.</summary>
    public const string ActionAutomationForbidden = "alarms.action.automation_forbidden";

    /// <summary>An action did not finish within its timeout (30 s).</summary>
    public const string ActionTimeout = "alarms.action.timeout";

    /// <summary>An action kind whose module is not available yet (automations, snapshots, bookmarks, scripts): ignored.</summary>
    public const string ActionUnavailable = "alarms.action.unavailable";

    /// <summary>An action failed with an unexpected exception.</summary>
    public const string ActionFailed = "alarms.action.failed";

    /// <summary>Gets every code of this module.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        RuleScopeEmpty, RuleKeyInvalid, RuleKeyDuplicate, RulePriorityRange, RuleDelayRange, RuleEventKindUnknown, RuleCalendarUnknown,
        RuleProcedureUnknown, RuleCountRange, RuleStepsRange, RuleAbsentPosition, RuleEscalationOrder, RuleEscalationInvalid, RuleExpressionInvalid, RuleConditionNotBool,
        RuleTriggerEmpty, RuleNotFound, RuleInvalid, OverrideNotFound, NotFound, AlreadyAcknowledged, InvalidState, CloseReportRequired, CloseWhileActive, ShelveTooLong, ShelveDuration,
        CommentLength, AttachmentsTooMany, AttachmentInvalid, AttachmentsWaiting, TransferTarget, TransferTargetCannotSee, BatchTooLarge, Forbidden, ProcedureIncomplete, ProcedureStepUnknown, ProcedureAnswerInvalid, ProcedureNotFound,
        ProcedureInvalid, ProcedureStepsRange, ProcedureStepIdInvalid, ProcedureStepIdDuplicate, ProcedureBranchUnknown, ProcedureBranchCycle,
        ProcedureParametersInvalid, ProcedureInUse, OverrideInvalid, OverrideScopeInvalid, RuleTitleInvalid, RuleActionInvalid, ActionNoSource, ActionNoCamera, ActionAutomationForbidden,
        ActionTimeout, ActionUnavailable, ActionFailed,
    ];
}
