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

    [LoggerMessage(3030, LogLevel.Error, "Script {Key}: the call {Method} failed in the node")]
    public static partial void CallFailed(ILogger logger, Exception exception, string key, string method);

    [LoggerMessage(3031, LogLevel.Warning, "HTTP entry {Endpoint}: a request of script {Key} got no answer")]
    public static partial void RequestFailed(ILogger logger, Exception exception, string endpoint, string key);

    [LoggerMessage(3032, LogLevel.Error, "HTTP entry {Endpoint}: a request of script {Key} was not sent, a secret cannot be read")]
    public static partial void EndpointSecretMissing(ILogger logger, string endpoint, string key);

    [LoggerMessage(3050, LogLevel.Information, "[script {Key}] {Message}")]
    public static partial void ScriptLog(ILogger logger, string key, string message);
}
