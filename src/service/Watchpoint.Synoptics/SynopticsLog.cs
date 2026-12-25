using Microsoft.Extensions.Logging;

namespace Watchpoint.Synoptics;

/// <summary>The log messages of synoptics (spec SYN §13, events 3360–3399).</summary>
internal static partial class SynopticsLog
{
    [LoggerMessage(EventId = 3370, Level = LogLevel.Debug, Message = "Synoptic {Id} migrated v{From} → v{To} on read")]
    public static partial void MigratedOnRead(ILogger logger, Guid id, int from, int to);
}
