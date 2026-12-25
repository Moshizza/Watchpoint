namespace Watchpoint.Automations.Contracts;

/// <summary>Problem and error codes of the automations module (spec AUT §11): data with arguments and the JSON pointer of the field, never message text.</summary>
public static class AutomationErrors
{
    /// <summary>Another automation has the key (argument <c>key</c>).</summary>
    public const string KeyDuplicate = "aut.key.duplicate";

    /// <summary>A kind of trigger or step this version cannot run (argument <c>type</c>).</summary>
    public const string BlockNotAvailable = "aut.block.not_available";

    /// <summary>The automations engine does not run yet: a warning on an enabled automation.</summary>
    public const string EngineNotAvailable = "aut.engine.not_available";

    /// <summary>The trigger names an event no device type of its scope has (argument <c>kind</c>).</summary>
    public const string EventUnknown = "aut.trigger.event_unknown";

    /// <summary>The scope of the trigger names nothing.</summary>
    public const string ScopeEmpty = "aut.trigger.scope_empty";

    /// <summary>The flow has no step.</summary>
    public const string FlowEmpty = "aut.flow.empty";

    /// <summary>More than one step has no predecessor, so that the first one is not clear (argument <c>steps</c>).</summary>
    public const string FlowStart = "aut.flow.start_unclear";

    /// <summary>Steps lead back to themselves (argument <c>steps</c>).</summary>
    public const string FlowCycle = "aut.flow.cycle";

    /// <summary>An edge names a step that does not exist (argument <c>step</c>).</summary>
    public const string FlowStepUnknown = "aut.flow.step_unknown";

    /// <summary>A step has two next steps for one outcome (arguments <c>step</c>, <c>branch</c>).</summary>
    public const string FlowBranchTwice = "aut.flow.branch_twice";

    /// <summary>An edge has a branch its step does not have (arguments <c>step</c>, <c>branch</c>, <c>allowed</c>).</summary>
    public const string FlowBranchUnknown = "aut.flow.branch_unknown";

    /// <summary>An expression does not compile (arguments: the diagnostic <c>code</c>, its position and its arguments).</summary>
    public const string ExpressionInvalid = "aut.expression.invalid";

    /// <summary>The value of an expression or placeholder does not fit (arguments <c>expected</c>, <c>actual</c>).</summary>
    public const string ValueType = "aut.expression.type";

    /// <summary>A placeholder names nothing this automation has at that point (argument <c>name</c>).</summary>
    public const string PlaceholderUnknown = "aut.placeholder.unknown";

    /// <summary>A calendar does not exist (argument <c>calendar</c>).</summary>
    public const string CalendarUnknown = "aut.calendar.unknown";

    /// <summary>A variable does not exist (argument <c>name</c>).</summary>
    public const string VariableUnknown = "aut.variable.unknown";

    /// <summary>No device of the target has the command (argument <c>command</c>).</summary>
    public const string CommandUnsupported = "aut.command.unsupported";

    /// <summary>The target selects no device now: a warning.</summary>
    public const string TargetEmpty = "aut.target.empty";

    /// <summary>The device is not published yet, so that its commands and the rights on it cannot be checked (argument <c>id</c>).</summary>
    public const string TargetNotPublished = "aut.target.not_published";

    /// <summary>The automation has no usable identity (argument <c>reason</c>: <c>not_found</c>, <c>not_script</c>, <c>disabled</c>).</summary>
    public const string IdentityUnusable = "aut.identity.unusable";

    /// <summary>The identity may not do what a step does (arguments <c>identity</c>, <c>permission</c>, <c>count</c>, <c>devices</c>).</summary>
    public const string IdentityMissingRights = "aut.identity.missing_rights";

    /// <summary>The identity may do it at certain hours only (arguments as for the missing right): a warning.</summary>
    public const string IdentityRightsByCalendar = "aut.identity.rights_by_calendar";

    /// <summary>Who publishes does not have every right of the identity (arguments <c>identity</c>, <c>permission</c>, <c>reason</c>).</summary>
    public const string IdentityDelegation = "aut.identity.not_delegable";

    /// <summary>The command needs the approval of a second person, which an automation cannot ask for (argument <c>command</c>).</summary>
    public const string ApprovalRequired = "aut.command.approval_required";

    /// <summary>The flow ended with the status failed.</summary>
    public const string FlowFailed = "aut.flow.failed";

    /// <summary>A run took longer or more steps than its limits allow.</summary>
    public const string LimitsExceeded = "aut.limits.exceeded";

    /// <summary>A placeholder in the target of a step gave no device, place, server or tag.</summary>
    public const string StepTargetInvalid = "aut.step.target_invalid";

    /// <summary>The value for a variable is unknown or of another type.</summary>
    public const string StepValueUnknown = "aut.step.value_unknown";

    /// <summary>The condition of a property trigger names no property, so that nothing tells when it changes.</summary>
    public const string TriggerNoProperty = "aut.trigger.no_property";

    /// <summary>Marking an automation as safety needs a permission (argument <c>permission</c>).</summary>
    public const string SafetyNotAllowed = "aut.safety.not_allowed";
}
