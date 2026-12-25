using Microsoft.Extensions.Logging;

namespace Watchpoint.Integrations.Hosting;

/// <summary>Log events of integration hosts (IHO §13, event ids 1950–1999).</summary>
internal static partial class HostingLog
{
    [LoggerMessage(1950, LogLevel.Information, "Host {HostId} ({Kind}) ready, version {Version}, pid {Pid}")]
    public static partial void HostReady(ILogger logger, string hostId, string kind, string version, int pid);

    [LoggerMessage(1951, LogLevel.Warning, "Host {HostId} exited with code {ExitCode} ({Reason}); restart in {Delay}")]
    public static partial void HostExited(ILogger logger, string hostId, int exitCode, string reason, string delay);

    [LoggerMessage(1952, LogLevel.Error, "Host {HostId} crash loop; faulted for {Cooldown}")]
    public static partial void HostCrashLoop(ILogger logger, string hostId, TimeSpan cooldown);

    [LoggerMessage(1953, LogLevel.Warning, "Host {HostId} hung ({Reason}); killing")]
    public static partial void HostHung(ILogger logger, string hostId, string reason);

    [LoggerMessage(1955, LogLevel.Warning, "Resource limiter {Limiter} unavailable; using {Fallback}")]
    public static partial void LimiterFallback(ILogger logger, string limiter, string fallback);

    [LoggerMessage(1968, LogLevel.Warning, "Host {HostId}: limits not applied by {Limiter}: {Reason}")]
    public static partial void LimitsNotApplied(ILogger logger, string hostId, string limiter, string reason);

    [LoggerMessage(1956, LogLevel.Information, "Host {HostId} session {SessionId} ended")]
    public static partial void SessionEnded(ILogger logger, string hostId, string sessionId);

    [LoggerMessage(1957, LogLevel.Warning, "Host session refused for host {HostId}: {Code}")]
    public static partial void SessionRefused(ILogger logger, string hostId, string code);

    [LoggerMessage(1958, LogLevel.Warning, "Connection {ConnectionId}: {Count} log events dropped by the host's rate cap")]
    public static partial void LogEventsDropped(ILogger logger, Guid connectionId, long count);

    [LoggerMessage(1959, LogLevel.Warning, "Connection {ConnectionId} asked for undeclared secret field {Field}; refused")]
    public static partial void SecretUndeclared(ILogger logger, Guid connectionId, string field);

    [LoggerMessage(1967, LogLevel.Warning, "Host {HostId}: a host observer failed")]
    public static partial void ObserverFailed(ILogger logger, string hostId, Exception exception);

    [LoggerMessage(1964, LogLevel.Information, "Host {HostId} starting for group {GroupKey}")]
    public static partial void HostStarting(ILogger logger, string hostId, string groupKey);

    [LoggerMessage(1965, LogLevel.Debug, "Host {HostId}: ignored message {Kind}")]
    public static partial void MessageIgnored(ILogger logger, string hostId, string kind);

    [LoggerMessage(1966, LogLevel.Information, "Host link listening on {Endpoint}")]
    public static partial void Listening(ILogger logger, string endpoint);

    [LoggerMessage(1961, LogLevel.Information, "Remote host {HostId} session {Resumed} from {Address}")]
    public static partial void RemoteSession(ILogger logger, string hostId, string resumed, string address);

    [LoggerMessage(1962, LogLevel.Warning, "Remote host {HostId} link lost")]
    public static partial void RemoteLinkLost(ILogger logger, string hostId);

    [LoggerMessage(1963, LogLevel.Warning, "Remote host {HostId} dropped {Count} buffered observations")]
    public static partial void RemoteBufferDropped(ILogger logger, string hostId, long count);

    [LoggerMessage(1971, LogLevel.Warning, "Remote host link refused a client certificate from {Address}: {Reason} (subject {Subject}, thumbprint {Thumbprint})")]
    public static partial void RemoteAuthenticationRefused(ILogger logger, string address, string reason, string subject, string thumbprint);

    [LoggerMessage(1972, LogLevel.Warning, "Remote host link: server certificate not renewed; keeping the current one")]
    public static partial void RemoteServerCertificateFailed(ILogger logger, Exception exception);

    [LoggerMessage(1973, LogLevel.Error, "Remote host link cannot listen on {Urls}; remote hosts cannot connect to this node")]
    public static partial void RemoteListenerFailed(ILogger logger, string urls, Exception exception);

    [LoggerMessage(1974, LogLevel.Warning, "Connection {ConnectionId}: the old instance on host {HostId} may still run")]
    public static partial void OldInstanceMayRun(ILogger logger, Guid connectionId, string hostId);

    [LoggerMessage(1975, LogLevel.Warning, "Host {HostId} restarts to end an instance of connection {ConnectionId}; restarted with it: {Others}")]
    public static partial void RestartingForInstance(ILogger logger, string hostId, Guid connectionId, string others);
}
