using Microsoft.Extensions.Logging;

namespace Watchpoint.Automations;

/// <summary>Log messages of the automations (spec AUT §11, event ids 2900–2999).</summary>
internal static partial class AutomationsLog
{
    [LoggerMessage(2930, LogLevel.Warning, "Automation {Key} cannot run any more: {Problems}")]
    public static partial void CannotRun(ILogger logger, string key, string problems);

    [LoggerMessage(2931, LogLevel.Error, "The trigger of automation {Key} could not be evaluated for record {RecordId}")]
    public static partial void TriggerFailed(ILogger logger, string key, Guid recordId, Exception exception);
}
