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

    /// <summary>An expression does not compile (arguments: the diagnostic <c>code</c> and its position).</summary>
    public const string RuleExpressionInvalid = "alarms.rule.expression_invalid";

    /// <summary>A condition is not a boolean expression.</summary>
    public const string RuleConditionNotBool = "alarms.rule.condition_not_bool";

    /// <summary>A trigger has no event kind, or a health trigger matches nothing.</summary>
    public const string RuleTriggerEmpty = "alarms.rule.trigger_empty";

    /// <summary>Gets every code of this module.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        RuleScopeEmpty, RuleKeyInvalid, RuleKeyDuplicate, RulePriorityRange, RuleDelayRange, RuleEventKindUnknown, RuleCalendarUnknown,
        RuleProcedureUnknown, RuleCountRange, RuleStepsRange, RuleAbsentPosition, RuleEscalationOrder, RuleExpressionInvalid, RuleConditionNotBool,
        RuleTriggerEmpty,
    ];
}
