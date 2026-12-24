using Microsoft.Extensions.Logging;

namespace Watchpoint.Identity;

/// <summary>Log messages of the sessions read from the database (spec IDN §6.2, §14), event ids 2751–2753.</summary>
public static partial class IdentityLog
{
    /// <summary>Logs event 2751 Warning: the sessions could not be read (once per outage).</summary>
    [LoggerMessage(EventId = 2751, Level = LogLevel.Warning, Message = "The sessions could not be read; trying again until the database answers")]
    public static partial void SessionReadFailed(ILogger logger, Exception exception);

    /// <summary>Logs event 2752 Error: this node cannot know which sessions the other nodes revoked.</summary>
    [LoggerMessage(EventId = 2752, Level = LogLevel.Error, Message = "The sessions revoked by the other nodes could not be read for {Seconds} s: this node only lets operators look until the database answers")]
    public static partial void SessionsUnconfirmed(ILogger logger, double seconds);

    /// <summary>Logs event 2753 Information: the sessions are confirmed again.</summary>
    [LoggerMessage(EventId = 2753, Level = LogLevel.Information, Message = "The sessions could be read again: this node accepts changes again")]
    public static partial void SessionsConfirmed(ILogger logger);
}
