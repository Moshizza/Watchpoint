using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;

namespace Watchpoint.Federation;

internal static partial class FederationLog
{
    [LoggerMessage(EventId = 3630, Level = LogLevel.Information, Message = "Invitation for federation link {LinkId} created, valid until {ExpiresAt}")]
    public static partial void Invited(ILogger logger, Guid linkId, DateTimeOffset expiresAt);

    [LoggerMessage(EventId = 3631, Level = LogLevel.Information, Message = "Federation link {LinkId} paired with site {Site} (CA {Fingerprint}): {Status}")]
    public static partial void Paired(ILogger logger, Guid linkId, Guid site, string fingerprint, FederationLinkStatus status);

    [LoggerMessage(EventId = 3632, Level = LogLevel.Warning, Message = "Request to pair from {Address} refused: {Reason}")]
    public static partial void PairRefused(ILogger logger, string address, string reason);

    [LoggerMessage(EventId = 3633, Level = LogLevel.Information, Message = "Federation link {LinkId} is now {Status}")]
    public static partial void StatusChanged(ILogger logger, Guid linkId, FederationLinkStatus status);

    [LoggerMessage(EventId = 3634, Level = LogLevel.Information, Message = "Listening for other sites on {Address}")]
    public static partial void Listening(ILogger logger, string address);

    [LoggerMessage(EventId = 3635, Level = LogLevel.Information, Message = "No link needs the listener for other sites any more; it is closed")]
    public static partial void Closed(ILogger logger);

    [LoggerMessage(EventId = 3636, Level = LogLevel.Error, Message = "The listener for other sites on {Addresses} could not be opened, closed or renewed; tried again within an hour")]
    public static partial void ListenerFailed(ILogger logger, Exception exception, string addresses);

    [LoggerMessage(EventId = 3637, Level = LogLevel.Warning, Message = "{Address} did not answer the request to pair: {Reason}")]
    public static partial void PairingFailed(ILogger logger, string address, string reason);
}
