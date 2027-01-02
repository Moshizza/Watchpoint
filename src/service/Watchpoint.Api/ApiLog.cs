using Microsoft.Extensions.Logging;

namespace Watchpoint.Api;

/// <summary>Log events of the API (event ids 2000–2199, spec API §10).</summary>
internal static partial class ApiLog
{
    [LoggerMessage(EventId = 2001, Level = LogLevel.Error, Message = "Unhandled exception for {Method} {Route} trace {TraceId}")]
    public static partial void UnhandledException(ILogger logger, string method, string route, string traceId, Exception exception);

    [LoggerMessage(EventId = 2038, Level = LogLevel.Warning, Message = "{Method} {Route} was not completed: the database ended the write because of another one (trace {TraceId})")]
    public static partial void WriteCollided(ILogger logger, string method, string route, string traceId, Exception exception);

    [LoggerMessage(EventId = 2040, Level = LogLevel.Warning, Message = "{Method} {Route} wrote something that only one database server has: the second one did not answer in time (trace {TraceId})")]
    public static partial void WriteUnconfirmed(ILogger logger, string method, string route, string traceId, Exception exception);

    [LoggerMessage(EventId = 2002, Message = "{Method} {Route} → {Status} in {DurationMs} ms (user {UserId}, session {SessionId}, client {ClientKind})")]
    public static partial void Request(ILogger logger, LogLevel level, string method, string route, int status, double durationMs, string userId, string sessionId, string clientKind);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Warning, Message = "A request without sign-in to {Route} had a body over {MaxBytes} bytes and was refused (logged once a minute)")]
    public static partial void UnauthenticatedBodyTooLarge(ILogger logger, long maxBytes, string route);

    [LoggerMessage(EventId = 2010, Level = LogLevel.Information, Message = "Live connection {ConnectionId} opened for session {SessionId} ({ClientKind})")]
    public static partial void LiveOpened(ILogger logger, string connectionId, string sessionId, string clientKind);

    [LoggerMessage(EventId = 2011, Level = LogLevel.Information, Message = "Live connection {ConnectionId} closed: {Reason}")]
    public static partial void LiveClosed(ILogger logger, string connectionId, string reason);

    [LoggerMessage(EventId = 2012, Level = LogLevel.Warning, Message = "Live connection {ConnectionId} overflowed: {Pending} pending")]
    public static partial void LiveOverflowed(ILogger logger, string connectionId, int pending);

    [LoggerMessage(EventId = 2013, Level = LogLevel.Warning, Message = "Live connection {ConnectionId} closed as overloaded")]
    public static partial void LiveOverloaded(ILogger logger, string connectionId);

    [LoggerMessage(EventId = 2014, Level = LogLevel.Warning, Message = "Live connection {ConnectionId} failed in {Operation}")]
    public static partial void LiveFailed(ILogger logger, string connectionId, string operation, Exception exception);

    [LoggerMessage(EventId = 2015, Level = LogLevel.Warning, Message = "Live subscription {SubscriptionId} to {Topic} could not deliver a change; it gets a fresh snapshot")]
    public static partial void LiveDeliveryFailed(ILogger logger, string subscriptionId, string topic, Exception exception);

    [LoggerMessage(EventId = 2016, Level = LogLevel.Warning, Message = "Live subscription {SubscriptionId} to {Topic} sent no resync after an overflow; it is asked again")]
    public static partial void LiveResyncMissing(ILogger logger, string subscriptionId, string topic);

    [LoggerMessage(EventId = 2037, Level = LogLevel.Debug, Message = "Live connection {ConnectionId}: call of {Method} refused with {Code}")]
    public static partial void LiveCallRefused(ILogger logger, string connectionId, string method, string code);

    [LoggerMessage(EventId = 2039, Level = LogLevel.Error, Message = "Job {Kind} {JobId} failed")]
    public static partial void JobFailed(ILogger logger, string kind, Guid jobId, Exception exception);
}
