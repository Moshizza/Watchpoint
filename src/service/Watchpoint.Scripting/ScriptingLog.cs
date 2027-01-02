using Microsoft.Extensions.Logging;

namespace Watchpoint.Scripting;

/// <summary>The log events of scripting (SCR §13, ids 3000–3099).</summary>
internal static partial class ScriptingLog
{
    [LoggerMessage(3000, LogLevel.Information, "Script host ready (V8 {V8Version}), {Scripts} scripts deployed")]
    public static partial void HostReady(ILogger logger, string v8Version, int scripts);

    [LoggerMessage(3001, LogLevel.Error, "Script host exited ({ExitCode}); restarting")]
    public static partial void HostExited(ILogger logger, string exitCode);

    [LoggerMessage(3002, LogLevel.Warning, "Script host session refused: {Reason}")]
    public static partial void SessionRefused(ILogger logger, string reason);

    [LoggerMessage(3003, LogLevel.Error, "Script host in a crash loop; next try in {Cooldown}")]
    public static partial void CrashLoop(ILogger logger, TimeSpan cooldown);

    [LoggerMessage(3010, LogLevel.Information, "Script {Key} v{Version} deployed in {ElapsedMs} ms")]
    public static partial void Deployed(ILogger logger, string key, long version, long elapsedMs);

    [LoggerMessage(3011, LogLevel.Warning, "Script {Key} v{Version} not deployed: {Error}")]
    public static partial void DeployFailed(ILogger logger, string key, long version, string error);

    [LoggerMessage(3012, LogLevel.Warning, "The published scripts could not be read; what runs goes on, and it is tried again")]
    public static partial void NotRead(ILogger logger, Exception exception);

    [LoggerMessage(3020, LogLevel.Warning, "Script {Key} invocation {Handler} failed: {Error}")]
    public static partial void InvocationFailed(ILogger logger, string key, string handler, string error);

    [LoggerMessage(3021, LogLevel.Warning, "Script {Key} limit breached: {Limit}")]
    public static partial void LimitBreached(ILogger logger, string key, string limit);

    [LoggerMessage(3022, LogLevel.Error, "Script {Key} suspended after {Failures} failures")]
    public static partial void Suspended(ILogger logger, string key, int failures);

    [LoggerMessage(3023, LogLevel.Information, "Script {Key} resumed")]
    public static partial void Resumed(ILogger logger, string key);

    [LoggerMessage(3024, LogLevel.Warning, "Script {Key} isolate terminated: {Error}; deploying it again")]
    public static partial void IsolateFaulted(ILogger logger, string key, string error);

    [LoggerMessage(3025, LogLevel.Warning, "Script {Key} was not started for {Count} things that happened: {Reason}")]
    public static partial void NotStarted(ILogger logger, string key, long count, string reason);

    [LoggerMessage(3026, LogLevel.Warning, "Script {Key} v{Version}: its handler on.{Kind} never starts: {Reason}")]
    public static partial void TriggerRefused(ILogger logger, string key, long version, string kind, string reason);

    [LoggerMessage(3027, LogLevel.Warning, "Script {Key} v{Version}: its handler on.{Kind} does not start until the site has what it names: {Reason}")]
    public static partial void TriggerNamesNothing(ILogger logger, string key, long version, string kind, string reason);

    [LoggerMessage(3028, LogLevel.Information, "Scripts of this node listen to {Stream} from position {Position} on; what was before starts nothing")]
    public static partial void Listening(ILogger logger, string stream, long position);

    [LoggerMessage(3029, LogLevel.Error, "Script {Key}: the call of its handler {Handler} failed in the node")]
    public static partial void TriggerFailed(ILogger logger, Exception exception, string key, string handler);

    [LoggerMessage(3033, LogLevel.Warning, "The log {Stream} could not be read for the scripts; it is tried again")]
    public static partial void LogNotRead(ILogger logger, Exception exception, string stream);

    [LoggerMessage(3034, LogLevel.Error, "The record {Id} ({Kind}) started no script: it could not be matched")]
    public static partial void RecordNotMatched(ILogger logger, Exception exception, Guid id, string kind);

    [LoggerMessage(3035, LogLevel.Warning, "The record {Id} ({Kind}) started no script: this node does not know what it is about; told once a minute")]
    public static partial void RecordUnknown(ILogger logger, Guid id, string kind);

    [LoggerMessage(3036, LogLevel.Information, "No script of this node listens to {Stream} any more; what happens from now on starts nothing")]
    public static partial void ListensNoMore(ILogger logger, string stream);

    [LoggerMessage(3030, LogLevel.Error, "Script {Key}: the call {Method} failed in the node")]
    public static partial void CallFailed(ILogger logger, Exception exception, string key, string method);

    [LoggerMessage(3031, LogLevel.Warning, "HTTP entry {Endpoint}: a request of script {Key} got no answer")]
    public static partial void RequestFailed(ILogger logger, Exception exception, string endpoint, string key);

    [LoggerMessage(3032, LogLevel.Error, "HTTP entry {Endpoint}: a request of script {Key} was not sent, a secret cannot be read")]
    public static partial void EndpointSecretMissing(ILogger logger, string endpoint, string key);

    [LoggerMessage(3037, LogLevel.Information, "Script {Script} is gone: {Devices} devices it had defined were removed")]
    public static partial void DevicesRemoved(ILogger logger, Guid script, int devices);

    [LoggerMessage(3038, LogLevel.Warning, "The devices that scripts define could not be looked after; it is tried again")]
    public static partial void DevicesNotLookedAfter(ILogger logger, Exception exception);

    [LoggerMessage(3039, LogLevel.Warning, "An audit record about the devices of a script is not written yet; it is tried again")]
    public static partial void AuditFailed(ILogger logger, Exception exception);

    [LoggerMessage(3040, LogLevel.Error, "Audit records about the devices of scripts are lost: {Lost} so far, the last one {Action}")]
    public static partial void AuditLost(ILogger logger, string action, long lost);

    [LoggerMessage(3041, LogLevel.Warning, "A request to a webhook of script {Key} was refused: {Reason} (at most once a minute for each reason)")]
    public static partial void HookRefused(ILogger logger, string key, string reason);

    [LoggerMessage(3042, LogLevel.Warning, "The webhooks of scripts could not be looked after; it is tried again")]
    public static partial void HooksNotLookedAfter(ILogger logger, Exception exception);

    [LoggerMessage(3043, LogLevel.Error, "Script {Key}: a request to its webhook {Hook} could not be noted in the database")]
    public static partial void HookNotNoted(ILogger logger, Exception exception, string key, string hook);

    [LoggerMessage(3050, LogLevel.Information, "[script {Key}] {Message}")]
    public static partial void ScriptLog(ILogger logger, string key, string message);
}
