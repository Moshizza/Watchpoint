namespace Watchpoint.Automations.Contracts;

/// <summary>Problem and error codes of the automations module (spec AUT §11): data with arguments and the JSON pointer of the field, never message text.</summary>
public static class AutomationErrors
{
    /// <summary>Another automation has the key (argument <c>key</c>).</summary>
    public const string KeyDuplicate = "aut.key.duplicate";

    /// <summary>A kind of trigger or step this version cannot run (argument <c>type</c>).</summary>
    public const string BlockNotAvailable = "aut.block.not_available";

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

    /// <summary>Steps hold others deeper than allowed (argument <c>max</c>).</summary>
    public const string FlowTooDeep = "aut.flow.too_deep";

    /// <summary>An edge names a step that does not exist (argument <c>step</c>).</summary>
    public const string FlowStepUnknown = "aut.flow.step_unknown";

    /// <summary>A step has two next steps for one outcome (arguments <c>step</c>, <c>branch</c>).</summary>
    public const string FlowBranchTwice = "aut.flow.branch_twice";

    /// <summary>An edge has a branch its step does not have (arguments <c>step</c>, <c>branch</c>, <c>allowed</c>).</summary>
    public const string FlowBranchUnknown = "aut.flow.branch_unknown";

    /// <summary>A published automation uses an attribute in a way that does not fit its type (EXP §4.5): it goes on as before (warning), and only an expression that changes is refused.</summary>
    public const string AttributesUnchecked = "aut.expression.attributes_unchecked";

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

    /// <summary>A step names a device that is no camera (argument <c>id</c>).</summary>
    public const string TargetNotCamera = "aut.target.not_camera";

    /// <summary>A step names an alarm that the run does not know from its trigger or from a step before.</summary>
    public const string AlarmNotOfRun = "aut.alarm.not_of_run";

    /// <summary>The target selects no device now: a warning.</summary>
    public const string TargetEmpty = "aut.target.empty";

    /// <summary>The target of a command names nothing, so it would be every device.</summary>
    public const string TargetUnlimited = "aut.target.unlimited";

    /// <summary>The device is not published yet, so that its commands and the rights on it cannot be checked (argument <c>id</c>).</summary>
    public const string TargetNotPublished = "aut.target.not_published";

    /// <summary>The automation has no usable identity (argument <c>reason</c>: <c>not_found</c>, <c>not_script</c>, <c>disabled</c>).</summary>
    public const string IdentityUnusable = "aut.identity.unusable";

    /// <summary>The identity may not do what a step does (arguments <c>identity</c>, <c>permission</c>, <c>count</c>, <c>devices</c>).</summary>
    public const string IdentityMissingRights = "aut.identity.missing_rights";

    /// <summary>The identity sees only alarms of some priorities (arguments <c>identity</c>, <c>min</c>, <c>max</c>, <c>count</c>, <c>devices</c>).</summary>
    public const string IdentityPriorities = "aut.identity.priorities";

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

    /// <summary>The devices of a step did not answer within its time.</summary>
    public const string StepTimedOut = "aut.step.timed_out";

    /// <summary>A device did not carry out the command.</summary>
    public const string StepCommandFailed = "aut.step.command_failed";

    /// <summary>The node stopped while a step was under way, and nothing says that its command was sent: it is not sent again.</summary>
    public const string StepOutcomeUnknown = "aut.step.outcome_unknown";

    /// <summary>It is not known whether a step that is no command was done: no answer came in its time.</summary>
    public const string StepEffectUnknown = "aut.step.effect_unknown";

    /// <summary>Nobody answered the question of a step in time, and it has no answer for that case.</summary>
    public const string StepNotAnswered = "aut.step.not_answered";

    /// <summary>A question is not open: somebody answered it, its time is over, or it is not for whoever asks.</summary>
    public const string TaskOver = "aut.task.over";

    /// <summary>The text of a step came out empty.</summary>
    public const string StepTextEmpty = "aut.step.text_empty";

    /// <summary>An automation shows nothing there any more, or not to whoever asks.</summary>
    public const string ScreenNotFound = "aut.screen.not_found";

    /// <summary>No camera is linked to the device of a step.</summary>
    public const string StepNoCamera = "aut.step.no_camera";

    /// <summary>No recipient of a message can be reached.</summary>
    public const string StepNobodyNotified = "aut.step.nobody_notified";

    /// <summary>The automation of a run or start was deleted.</summary>
    public const string AutomationDeleted = "aut.run.automation_deleted";

    /// <summary>A newer run of the automation took the place of this one.</summary>
    public const string RunReplaced = "aut.run.replaced";

    /// <summary>The log of the runs was lost, restored or full: what this run did last is not known.</summary>
    public const string RunInterrupted = "aut.run.interrupted";

    /// <summary>The run met an error of the program; the node's log has it.</summary>
    public const string RunFailed = "aut.run.internal";

    /// <summary>The version of the run is not there any more, or cannot run.</summary>
    public const string RunVersionGone = "aut.run.version_gone";

    /// <summary>Somebody ended the run, or the start before it ran.</summary>
    public const string RunCancelled = "aut.run.cancelled";

    /// <summary>The run does not exist, or whoever asks may not see it.</summary>
    public const string RunNotFound = "aut.run.not_found";

    /// <summary>Maintenance held the run longer than its start may be old: it was ended instead of resumed.</summary>
    public const string RunMaintenance = "aut.run.maintenance";

    /// <summary>Nobody resumed the run for as long as a run can be held.</summary>
    public const string RunHeldTooLong = "aut.run.held_too_long";

    /// <summary>Maintenance pauses the automation.</summary>
    public const string StartMaintenance = "aut.start.maintenance";

    /// <summary>The step was under way when the step around it ended: another way was first, or one failed.</summary>
    public const string StepStopped = "aut.step.stopped";

    /// <summary>The run has ended already.</summary>
    public const string RunNotRunning = "aut.run.not_running";

    /// <summary>The automation does not exist, or whoever asks may not see it (argument <c>id</c>).</summary>
    public const string AutomationNotFound = "aut.automation.not_found";

    /// <summary>The automation is started by something else than a person.</summary>
    public const string StartNotManual = "aut.start.not_manual";

    /// <summary>The automation cannot run any more, although it could when it was published.</summary>
    public const string StartCannotRun = "aut.start.cannot_run";

    /// <summary>A start was too old to run.</summary>
    public const string StartTooOld = "aut.start.too_old";

    /// <summary>The automation was switched off meanwhile.</summary>
    public const string StartDisabled = "aut.start.disabled";

    /// <summary>The automation runs already, and is to run once at a time.</summary>
    public const string StartRunning = "aut.start.running";

    /// <summary>As many runs of the automation as it allows run already.</summary>
    public const string StartParallelLimit = "aut.start.parallel_limit";

    /// <summary>Too many starts waited; this one was the oldest.</summary>
    public const string StartQueueFull = "aut.start.queue_full";

    /// <summary>More starts within a minute than the automation allows.</summary>
    public const string StartRateLimit = "aut.start.rate_limit";

    /// <summary>More starts within a minute, or more runs at once, than the site allows.</summary>
    public const string StartSiteLimit = "aut.start.site_limit";

    /// <summary>The automation led to this start itself, directly or through others.</summary>
    public const string StartLoop = "aut.start.loop";

    /// <summary>The value for a variable is unknown or of another type.</summary>
    public const string StepValueUnknown = "aut.step.value_unknown";

    /// <summary>The condition of a property trigger names no property, so that nothing tells when it changes.</summary>
    public const string TriggerNoProperty = "aut.trigger.no_property";

    /// <summary>A dry run took too long and was given up.</summary>
    public const string TestTooLong = "aut.test.too_long";

    /// <summary>A secret for a webhook was asked for, and the automation has another trigger.</summary>
    public const string HookNotWebhook = "aut.hook.not_webhook";

    /// <summary>The automation to start does not start by a call (trigger <c>called</c>).</summary>
    public const string CallNotCalled = "aut.call.not_called";

    /// <summary>The automation to start is off (warning).</summary>
    public const string CallDisabled = "aut.call.disabled";

    /// <summary>Automations would start each other in a circle (argument <c>automations</c>).</summary>
    public const string CallCircle = "aut.call.circle";

    /// <summary>More automations would start each other in a row than may (arguments <c>automations</c>, <c>max</c>).</summary>
    public const string CallTooDeep = "aut.call.too_deep";

    /// <summary>Another automation starts this one and what it gives would no longer fit (argument <c>automations</c>).</summary>
    public const string CallBreaksCaller = "aut.call.breaks_caller";

    /// <summary>Alarm rules or procedures start this automation, and it would no longer start for them (a warning).</summary>
    public const string CallBreaksAlarms = "aut.call.breaks_alarms";

    /// <summary>What a step gives does not fit the automation it starts, as it is now.</summary>
    public const string CallParameters = "aut.call.parameters";

    /// <summary>The automation a step waited for did not succeed.</summary>
    public const string CallFailed = "aut.call.failed";

    /// <summary>The times of a schedule never come: a day no month has, or a place where the sun never rises.</summary>
    public const string TriggerNever = "aut.trigger.never";

    /// <summary>Marking an automation as safety needs a permission (argument <c>permission</c>).</summary>
    public const string SafetyNotAllowed = "aut.safety.not_allowed";
}
