using Microsoft.Extensions.Logging;

namespace Watchpoint.Alarms;

/// <summary>Log messages of the alarms module, event ids 2600–2699 (spec ALM §17).</summary>
internal static partial class AlarmsLog
{
    [LoggerMessage(EventId = 2600, Level = LogLevel.Information, Message = "Alarm {AlarmId} raised by rule {RuleKey} on {Source} priority {Priority}")]
    public static partial void Raised(ILogger logger, Guid alarmId, string ruleKey, string source, int priority);

    [LoggerMessage(EventId = 2601, Level = LogLevel.Information, Message = "Alarm {AlarmId} {Transition} by {Actor}")]
    public static partial void Transition(ILogger logger, Guid alarmId, string transition, string actor);

    [LoggerMessage(EventId = 2602, Level = LogLevel.Information, Message = "Notification for alarm {AlarmId} ({Reason}) to groups {Groups}: no notification module yet")]
    public static partial void NotificationLogged(ILogger logger, Guid alarmId, string reason, string groups);

    [LoggerMessage(EventId = 2620, Level = LogLevel.Warning, Message = "Composite window for rule {RuleKey} evicted keys")]
    public static partial void CompositeEvicted(ILogger logger, string ruleKey);

    [LoggerMessage(EventId = 2640, Level = LogLevel.Warning, Message = "Rule {RuleId} does not compile and does not run: {Problems}")]
    public static partial void RuleNotCompiled(ILogger logger, Guid ruleId, string problems);

    [LoggerMessage(EventId = 2641, Level = LogLevel.Warning, Message = "Template {TemplateKey} could not be installed: {Code}")]
    public static partial void TemplateInvalid(ILogger logger, string templateKey, string code);

    [LoggerMessage(EventId = 2643, Level = LogLevel.Warning, Message = "The default rules could not be installed; the next change of devices or types tries again")]
    public static partial void TemplateInstallFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2644, Level = LogLevel.Error, Message = "The rules could not be compiled again after a change of the calendars; the next change tries again")]
    public static partial void CalendarRecompileFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2659, Level = LogLevel.Error, Message = "The rules could not be compiled again after the scripts declared other events; the next change tries again")]
    public static partial void EventKindRecompileFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2630, Level = LogLevel.Warning, Message = "Alarm action {Kind} for {AlarmId} failed: {Error}")]
    public static partial void ActionFailed(ILogger logger, string kind, Guid alarmId, string error);

    [LoggerMessage(EventId = 2631, Level = LogLevel.Warning, Message = "Alarm action {Kind} for {AlarmId} ignored: its module is not available")]
    public static partial void ActionUnavailable(ILogger logger, string kind, Guid alarmId);

    [LoggerMessage(EventId = 2632, Level = LogLevel.Error, Message = "Alarm action {Kind} for {AlarmId} threw")]
    public static partial void ActionException(ILogger logger, string kind, Guid alarmId, Exception exception);

    [LoggerMessage(EventId = 2633, Level = LogLevel.Information, Message = "Created the alarm action identity {UserId} (Script user \"Alarm actions\")")]
    public static partial void ActionIdentityCreated(ILogger logger, Guid userId);

    [LoggerMessage(EventId = 2634, Level = LogLevel.Warning, Message = "The alarm action identity could not be created; the first command action tries again")]
    public static partial void ActionIdentityFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2642, Level = LogLevel.Warning, Message = "The system alarm worker stopped and will retry")]
    public static partial void SystemStreamStopped(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2645, Level = LogLevel.Information, Message = "Record {RecordId} ({Kind}) of a system alarm is not written: partition {Partition} went to another node")]
    public static partial void SystemRecordDropped(ILogger logger, Guid recordId, string kind, int partition);

    [LoggerMessage(EventId = 2661, Level = LogLevel.Error, Message = "The event log refused record {RecordId} ({Kind}) of a system alarm for good ({Code}); it is not written, the ones after it are")]
    public static partial void SystemRecordRefused(ILogger logger, Guid recordId, string kind, string code);

    [LoggerMessage(EventId = 2662, Level = LogLevel.Warning, Message = "Record {RecordId} ({Kind}) of a system alarm could not be written for an unexpected reason; it waits with the ones after it and is tried again")]
    public static partial void SystemRecordWaits(ILogger logger, Guid recordId, string kind, Exception exception);

    [LoggerMessage(EventId = 2646, Level = LogLevel.Warning, Message = "Rule {RuleId} has a problem and does not run, or runs without some device types: {Problems}")]
    public static partial void RuleHasProblem(ILogger logger, Guid ruleId, string problems);

    /// <summary>Says what is wrong with a rule: that its attributes do not fit and it goes on (2656), and anything else (2646).</summary>
    public static void RuleRuns(ILogger logger, Internal.Rules.AlarmRuleService rules, Watchpoint.Kernel.Ids.AlarmRuleId rule, IReadOnlyList<Internal.Rules.AlarmRuleProblem> problems)
    {
        var paths = problems.Where(p => p.Code == Contracts.AlarmErrors.RuleAttributesUnchecked).Select(p => p.Path).ToList();
        if (paths.Count > 0)
        {
            RuleAttributesUnchecked(logger, rules.Get(rule).TryGetValue(out var found, out _) ? found.Key : null, rule.Value, string.Join(", ", paths));
        }

        if (paths.Count < problems.Count)
        {
            RuleHasProblem(logger, rule.Value, string.Join(',', problems.Select(p => p.Code).Where(c => c != Contracts.AlarmErrors.RuleAttributesUnchecked)));
        }
    }

    [LoggerMessage(EventId = 2656, Level = LogLevel.Warning, Message = "Rule {Key} ({RuleId}) asks for something its device types do not have, or uses their attributes in a way that does not fit; it goes on as before until its conditions are corrected: {Paths}")]
    public static partial void RuleAttributesUnchecked(ILogger logger, string? key, Guid ruleId, string paths);

    [LoggerMessage(EventId = 2647, Level = LogLevel.Error, Message = "The rules limited to places could not be compiled again after a device change")]
    public static partial void PlacesRecompileFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2648, Level = LogLevel.Warning, Message = "Rule {RuleId} goes on as it was before: what it names is not there yet: {Problems}")]
    public static partial void RuleGoesOn(ILogger logger, Guid ruleId, string problems);

    [LoggerMessage(EventId = 2649, Level = LogLevel.Error, Message = "The notification of alarm {AlarmId} was refused (attempt {Attempt}); after the third one it is given up and counts as having reached nobody")]
    public static partial void NotificationRefused(ILogger logger, Guid alarmId, int attempt, Exception exception);

    [LoggerMessage(EventId = 2650, Level = LogLevel.Error, Message = "The notifications in alarm record {RecordId} cannot be read and are not sent")]
    public static partial void NotificationUnreadable(ILogger logger, Guid recordId, Exception exception);

    [LoggerMessage(EventId = 2651, Level = LogLevel.Warning, Message = "Reading the alarm records for notifications ({Consumer}) stopped and will go on")]
    public static partial void NotifierStopped(ILogger logger, string consumer, Exception exception);

    [LoggerMessage(EventId = 2652, Level = LogLevel.Warning, Message = "The timeline of alarm {AlarmId} does not say what became of a notification ({Outcome})")]
    public static partial void NoteLost(ILogger logger, Guid alarmId, string outcome, Exception exception);

    [LoggerMessage(EventId = 2653, Level = LogLevel.Warning, Message = "The notifications of alarm {AlarmId} could not be stored; they wait and are tried again")]
    public static partial void NotificationWaits(ILogger logger, Guid alarmId, Exception exception);

    [LoggerMessage(EventId = 2654, Level = LogLevel.Warning, Message = "The files of alarms that are no longer needed are looked for again tomorrow: the history does not answer ({Code})")]
    public static partial void AttachmentsNotCleaned(ILogger logger, string code);

    [LoggerMessage(EventId = 2660, Level = LogLevel.Error, Message = "The record of alarm {AlarmId}, raised by {Source} {SourceId}, is refused for good: the alarm is not in the log, and no other node shows it")]
    public static partial void RaisedWithoutRecord(ILogger logger, Guid alarmId, string source, Guid? sourceId);

    [LoggerMessage(EventId = 2655, Level = LogLevel.Warning, Message = "The files of alarms that are no longer needed could not be let go; it is tried again tomorrow")]
    public static partial void AttachmentCleaningFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2658, Level = LogLevel.Warning, Message = "A record about an alarm could not be written to the audit; it is tried again unless it could not be made")]
    public static partial void AuditFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2657, Level = LogLevel.Error, Message = "The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start")]
    public static partial void AuditLost(ILogger logger, string action, long lost);
}
