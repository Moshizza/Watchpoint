using Microsoft.Extensions.Logging;

namespace Watchpoint.Integration.Ping;

/// <summary>Log events of the ping connector (spec C-PING §10, ids 5100–5199).</summary>
internal static partial class PingLog
{
    [LoggerMessage(EventId = 5100, Level = LogLevel.Information, Message = "Ping connector started with {Targets} targets ({Icmp} icmp, {Tcp} tcp, {Http} http)")]
    public static partial void Started(ILogger logger, int targets, int icmp, int tcp, int http);

    [LoggerMessage(EventId = 5101, Level = LogLevel.Warning, Message = "ICMP not permitted on this host; falling back to ping utility / failing: {Reason}")]
    public static partial void IcmpNotPermitted(ILogger logger, string reason);

    [LoggerMessage(EventId = 5110, Level = LogLevel.Debug, Message = "Target {TargetId} {Kind} round: {Result} in {ElapsedMs} ms")]
    public static partial void Round(ILogger logger, string targetId, string kind, string result, double elapsedMs);

    [LoggerMessage(EventId = 5111, Level = LogLevel.Information, Message = "Target {TargetId} state {From} → {To}")]
    public static partial void StateChanged(ILogger logger, string targetId, string from, string to);

    [LoggerMessage(EventId = 5120, Level = LogLevel.Warning, Message = "Round for {TargetId} skipped (previous still running)")]
    public static partial void RoundSkipped(ILogger logger, string targetId);

    [LoggerMessage(EventId = 5121, Level = LogLevel.Debug, Message = "Round for {TargetId} skipped again (previous still running)")]
    public static partial void RoundSkippedAgain(ILogger logger, string targetId);

    [LoggerMessage(EventId = 5122, Level = LogLevel.Information, Message = "Rounds for {TargetId} are on time again")]
    public static partial void OnTimeAgain(ILogger logger, string targetId);
}
