using Microsoft.Extensions.Logging;

namespace Watchpoint.Identity;

/// <summary>Log messages of directory and OIDC sign-in (spec IDN §8, §9, §14), event ids 2760–2769.</summary>
public static partial class IdentityLog
{
    /// <summary>Logs event 2760 Information: an external account was provisioned (created or linked).</summary>
    [LoggerMessage(EventId = 2760, Level = LogLevel.Information, Message = "External account of provider {ProviderId} {Action} as user {UserId}")]
    public static partial void ExternalUserProvisioned(ILogger logger, Guid providerId, string action, Guid userId);

    /// <summary>Logs event 2761 Warning: a directory server failed (the next one is tried).</summary>
    [LoggerMessage(EventId = 2761, Level = LogLevel.Warning, Message = "Directory server {Server} of provider {ProviderId} failed: {Reason}")]
    public static partial void DirectoryServerFailed(ILogger logger, string server, Guid providerId, string reason);

    /// <summary>Logs event 2762 Warning: the group mappings could not be applied (the sign-in continues).</summary>
    [LoggerMessage(EventId = 2762, Level = LogLevel.Warning, Message = "Group mappings of provider {ProviderId} not applied to user {UserId}: {Code}")]
    public static partial void MappingsNotApplied(ILogger logger, Guid providerId, Guid userId, string code);

    /// <summary>Logs event 2763 Error: the directory refused the service account or the search (configuration problem).</summary>
    [LoggerMessage(EventId = 2763, Level = LogLevel.Error, Message = "Directory provider {ProviderId}: {Operation} refused with LDAP result {ResultCode}")]
    public static partial void DirectoryOperationRefused(ILogger logger, Guid providerId, string operation, int resultCode);

    /// <summary>Logs event 2764 Warning: an external account matches a Watchpoint account of another source or provider.</summary>
    [LoggerMessage(EventId = 2764, Level = LogLevel.Warning, Message = "External account of provider {ProviderId} conflicts with user {UserId}; sign-in refused")]
    public static partial void ExternalAccountConflict(ILogger logger, Guid providerId, Guid userId);

    /// <summary>Logs event 2765 Warning: an OIDC sign-in failed (reason without token or code values).</summary>
    [LoggerMessage(EventId = 2765, Level = LogLevel.Warning, Message = "OIDC sign-in with provider {ProviderId} failed: {Code} ({Reason})")]
    public static partial void OidcSignInFailed(ILogger logger, Guid providerId, string code, string reason);
}
