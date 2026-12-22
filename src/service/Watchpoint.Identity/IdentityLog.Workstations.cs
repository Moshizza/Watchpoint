using Microsoft.Extensions.Logging;

namespace Watchpoint.Identity;

/// <summary>Log messages of desktop workstations (spec IDN §12.1, §14), event ids 2770–2779.</summary>
public static partial class IdentityLog
{
    /// <summary>Logs event 2770 Information: a workstation was enrolled.</summary>
    [LoggerMessage(EventId = 2770, Level = LogLevel.Information, Message = "Workstation {WorkstationId} enrolled ({Name}) with a code of user {UserId}")]
    public static partial void WorkstationEnrolled(ILogger logger, Guid workstationId, string name, Guid userId);

    /// <summary>Logs event 2771 Warning: a desktop sign-in certificate was refused (the caller only gets the generic error).</summary>
    [LoggerMessage(EventId = 2771, Level = LogLevel.Warning, Message = "Workstation certificate refused ({Subject}, serial {Serial}): {Reason}")]
    public static partial void WorkstationCertificateRefused(ILogger logger, string subject, string serial, string reason);

    /// <summary>Logs event 2772 Warning: a workstation was revoked.</summary>
    [LoggerMessage(EventId = 2772, Level = LogLevel.Warning, Message = "Workstation {WorkstationId} revoked by {Actor} ({Sessions} sessions revoked)")]
    public static partial void WorkstationRevoked(ILogger logger, Guid workstationId, Guid actor, int sessions);
}
