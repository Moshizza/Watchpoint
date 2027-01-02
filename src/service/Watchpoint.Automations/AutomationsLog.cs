using Microsoft.Extensions.Logging;

namespace Watchpoint.Automations;

/// <summary>Log messages of the automations (spec AUT §11, event ids 2900–2999).</summary>
internal static partial class AutomationsLog
{
    [LoggerMessage(2913, LogLevel.Warning, "A version of automation {Key} is not in memory and the database does not answer")]
    public static partial void WaitingForDatabase(ILogger logger, string key, Exception exception);

    [LoggerMessage(2930, LogLevel.Warning, "Automation {Key} cannot run any more: {Problems}")]
    public static partial void CannotRun(ILogger logger, string key, string problems);

    [LoggerMessage(2932, LogLevel.Warning, "Automation {Key} asks for something its device types do not have, or uses their attributes in a way that does not fit; it goes on as before until it is corrected: {Paths}")]
    public static partial void AttributesUnchecked(ILogger logger, string key, string paths);

    [LoggerMessage(2900, LogLevel.Information, "Automation {Key} run {RunId} started by {Trigger}")]
    public static partial void RunStarted(ILogger logger, string key, Guid runId, string trigger);

    [LoggerMessage(2901, LogLevel.Information, "Automation {Key} run {RunId} finished {Status} in {ElapsedMs} ms")]
    public static partial void RunFinished(ILogger logger, string key, Guid runId, string status, long elapsedMs);

    [LoggerMessage(2902, LogLevel.Information, "Automation {Key} did not start {Count} times: {Reason}")]
    public static partial void StartSkipped(ILogger logger, string key, int count, string reason);

    [LoggerMessage(2903, LogLevel.Information, "This node runs the automations from now on: {Open} runs go on, {Queued} starts wait")]
    public static partial void EngineActive(ILogger logger, int open, int queued);

    [LoggerMessage(2904, LogLevel.Error, "The engine of the automations stopped and starts again")]
    public static partial void EngineFailed(ILogger logger, Exception exception);

    [LoggerMessage(2905, LogLevel.Warning, "The automations wait for the event log: {Reason}")]
    public static partial void WaitingForLog(ILogger logger, string reason);

    [LoggerMessage(2906, LogLevel.Warning, "The snapshot of the automation runs could not be written; it is tried again")]
    public static partial void SnapshotFailed(ILogger logger, Exception exception);

    [LoggerMessage(2907, LogLevel.Error, "The log of the automation runs lacks records: wanted {Wanted}, first there {First}. Runs from before are ended")]
    public static partial void RecordsMissing(ILogger logger, long wanted, long first);

    [LoggerMessage(2908, LogLevel.Error, "{Count} automation runs were ended because the log of the runs lost records: {Keys}")]
    public static partial void RunsInterrupted(ILogger logger, int count, string keys);

    [LoggerMessage(2909, LogLevel.Error, "Automation {Key} run {RunId} met an error")]
    public static partial void RunFailed(ILogger logger, string key, Guid runId, Exception exception);

    [LoggerMessage(2910, LogLevel.Warning, "Automation {Key} step {StepId} failed: {Error}")]
    public static partial void StepFailed(ILogger logger, string key, string stepId, string error);

    [LoggerMessage(2911, LogLevel.Warning, "Automation {Key} run {RunId} step {StepId} outcome unknown after recovery")]
    public static partial void OutcomeUnknown(ILogger logger, string key, Guid runId, string stepId);

    [LoggerMessage(2912, LogLevel.Warning, "Automation {Key} protects life, but its identity lost the right to send commands before all others: they go with normal priority")]
    public static partial void PriorityLost(ILogger logger, string key);

    [LoggerMessage(2914, LogLevel.Warning, "The history of the automation runs could not be written; it is tried again. The runs go on")]
    public static partial void HistoryFailed(ILogger logger, Exception exception);

    [LoggerMessage(2915, LogLevel.Information, "Automation {Key} run {RunId} stands: maintenance pauses the automations")]
    public static partial void RunHeld(ILogger logger, string key, Guid runId);

    [LoggerMessage(2916, LogLevel.Error, "Automation {Key} run {RunId} failed, and the alarm that says so could not be raised: {Code}")]
    public static partial void AlarmNotRaised(ILogger logger, string key, Guid runId, string code);

    [LoggerMessage(2917, LogLevel.Warning, "Automation {Key} raises more than {Limit} alarms within a minute: the others are counted in the last one")]
    public static partial void TooManyAlarms(ILogger logger, string key, int limit);

    [LoggerMessage(2933, LogLevel.Warning, "Automation {Key} run {RunId}: alarm {AlarmId} is not asked for any more and may be missing: {Reason}")]
    public static partial void AlarmGivenUp(ILogger logger, string key, Guid runId, Guid alarmId, string reason);

    [LoggerMessage(2934, LogLevel.Information, "Automation {Key} run {RunId}: alarm {AlarmId} was raised late; the run went on without it")]
    public static partial void AlarmLate(ILogger logger, string key, Guid runId, Guid alarmId);

    [LoggerMessage(2918, LogLevel.Warning, "Automation {Key} was not started {Count} times from {Since:O} on, because no node was there at those times; the next one after them was {At:O}")]
    public static partial void StartsLeftOut(ILogger logger, string key, int count, DateTimeOffset since, DateTimeOffset at);

    [LoggerMessage(2919, LogLevel.Warning, "A webhook request for automation {Key} was refused: {Reason} (at most once a minute for each reason)")]
    public static partial void HookRefused(ILogger logger, string key, string reason);

    [LoggerMessage(2921, LogLevel.Warning, "The webhook secret of the deleted automation {Id} could not be deleted")]
    public static partial void HookSecretLeft(ILogger logger, Guid id, Exception exception);

    [LoggerMessage(2931, LogLevel.Error, "The trigger of automation {Key} could not be evaluated for record {RecordId}")]
    public static partial void TriggerFailed(ILogger logger, string key, Guid recordId, Exception exception);
}
