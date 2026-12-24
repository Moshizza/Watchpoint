using Microsoft.Extensions.Logging;

namespace Watchpoint.Health;

/// <summary>Log events of the health module (event ids 3700–3749, spec HLT §10).</summary>
internal static partial class HealthLog
{
    [LoggerMessage(EventId = 3700, Level = LogLevel.Warning, Message = "Health {Item} {Status}: {Metric}={Value}{Unit} (threshold {Threshold})")]
    public static partial void Degraded(ILogger logger, string item, string status, string metric, decimal value, string unit, string threshold);

    [LoggerMessage(EventId = 3701, Level = LogLevel.Information, Message = "Health {Item} recovered")]
    public static partial void Recovered(ILogger logger, string item);

    [LoggerMessage(EventId = 3702, Level = LogLevel.Warning, Message = "Health collector {Collector} failed; its items are Unknown")]
    public static partial void CollectorFailed(ILogger logger, string collector, Exception exception);

    [LoggerMessage(EventId = 3703, Level = LogLevel.Warning, Message = "Health snapshot could not be published")]
    public static partial void PublishFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3704, Level = LogLevel.Warning, Message = "Health event {Kind} for {Item} could not be published")]
    public static partial void EventFailed(ILogger logger, string kind, string item, Exception? exception);

    [LoggerMessage(EventId = 3705, Level = LogLevel.Warning, Message = "Health loop failed")]
    public static partial void LoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3706, Level = LogLevel.Warning, Message = "Health receiver {Receiver} failed")]
    public static partial void ReceiverFailed(ILogger logger, string receiver, Exception exception);

    [LoggerMessage(EventId = 3707, Level = LogLevel.Warning, Message = "Event log unavailable: {Count} health events wait for it")]
    public static partial void EventsWaiting(ILogger logger, int count, Exception exception);

    [LoggerMessage(EventId = 3708, Level = LogLevel.Information, Message = "This node now reports the site-wide health items")]
    public static partial void SiteReportStarted(ILogger logger);

    [LoggerMessage(EventId = 3709, Level = LogLevel.Information, Message = "This node no longer reports the site-wide health items")]
    public static partial void SiteReportStopped(ILogger logger);

    [LoggerMessage(EventId = 3710, Level = LogLevel.Information, Message = "Capacity recommendation: {Rule}")]
    public static partial void Recommended(ILogger logger, string rule);

    [LoggerMessage(EventId = 3711, Level = LogLevel.Warning, Message = "{Count} health events were not published before this node stopped")]
    public static partial void EventsNotPublished(ILogger logger, int count);

    [LoggerMessage(EventId = 3720, Level = LogLevel.Information, Message = "Diagnostic bundle {BundleId} created ({Bytes} bytes) by {User}")]
    public static partial void BundleCreated(ILogger logger, Guid bundleId, long bytes, Guid user);
}
