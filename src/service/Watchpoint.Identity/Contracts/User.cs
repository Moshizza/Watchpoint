using Watchpoint.Kernel.Ids;

namespace Watchpoint.Identity.Contracts;

/// <summary>The kind of user account (spec IDN §4).</summary>
public enum UserKind
{
    /// <summary>Individual human person.</summary>
    Person,

    /// <summary>Rights template for role/group mapping.</summary>
    Template,

    /// <summary>Automated script/service identity.</summary>
    Script,

    /// <summary>What another site may do here over its federation link (spec FED §7): holds rights, never signs in.</summary>
    Federation,

    /// <summary>Emergency break-glass account.</summary>
    BreakGlass,
}

/// <summary>What a kind of account can do (spec IDN §4).</summary>
public static class UserKinds
{
    /// <summary>U2: whether accounts of the kind can sign in. Templates, script users and federation identities only hold rights.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns><see langword="false"/> for a kind without authentication.</returns>
    public static bool SignsIn(this UserKind kind) => kind is not (UserKind.Template or UserKind.Script or UserKind.Federation);
}

/// <summary>Computed status of a user (spec IDN §4 rule U6).</summary>
public enum UserStatus
{
    /// <summary>Active and allowed to sign in.</summary>
    Active,

    /// <summary>Explicitly disabled.</summary>
    Disabled,

    /// <summary>Locked due to failed sign-in attempts.</summary>
    Locked,

    /// <summary>Outside its valid from/until lifetime window.</summary>
    Expired,
}

/// <summary>Authentication source of the user (spec IDN §4).</summary>
public enum AuthSource
{
    /// <summary>Local password authenticated via Argon2id.</summary>
    Local,

    /// <summary>LDAP / Active Directory.</summary>
    Directory,

    /// <summary>OpenID Connect.</summary>
    Oidc,

    /// <summary>No authentication credentials (templates and script identities).</summary>
    None,
}

/// <summary>Client software kind (spec IDN §4, §6.1).</summary>
public enum ClientKind
{
    /// <summary>Hardened Electron desktop application.</summary>
    Desktop,

    /// <summary>Web browser operation client.</summary>
    Web,

    /// <summary>Mobile application.</summary>
    Mobile,

    /// <summary>Direct API integration caller.</summary>
    Api,
}

/// <summary>
/// Which UI a session is signed into (spec MNT §5.1, §5.2). Only <see cref="ClientKind.Desktop"/> can be either; Web,
/// Mobile and Api are always <see cref="Operation"/> regardless of what is declared (see <see cref="ClientContext.EffectiveSide"/>).
/// </summary>
public enum SessionSide
{
    /// <summary>The supervision/operation UI; closed to non-exempt users during a site-wide maintenance period.</summary>
    Operation,

    /// <summary>The configuration UI (desktop only); never closed by maintenance mode.</summary>
    Configuration,
}

/// <summary>MFA enforcement policy for a user account (spec IDN §4).</summary>
public enum MfaPolicy
{
    /// <summary>Inherit the site-wide MFA policy.</summary>
    Inherit,

    /// <summary>Always require MFA.</summary>
    Required,

    /// <summary>MFA not required.</summary>
    NotRequired,
}

/// <summary>Session policy configuration for a user (spec IDN §4).</summary>
/// <param name="MaxConcurrentSessions">Max concurrent sessions allowed (0 = unlimited).</param>
/// <param name="IdleLock">How long nobody touches a client before its screen locks; zero: never (a display nobody touches).</param>
/// <param name="MaxSessionLength">Absolute maximum session length.</param>
public sealed record SessionPolicy(
    int MaxConcurrentSessions,
    TimeSpan IdleLock,
    TimeSpan MaxSessionLength)
{
    /// <summary>Default session policy.</summary>
    public static readonly SessionPolicy Default = new(
        MaxConcurrentSessions: 0,
        IdleLock: TimeSpan.FromMinutes(15),
        MaxSessionLength: TimeSpan.FromDays(7));
}

/// <summary>User account entity (spec IDN §4).</summary>
public sealed record User(
    UserId Id,
    string Login,
    string DisplayName,
    string? Email,
    string? Phone,
    string Language,
    string? TimeZone,
    UserKind Kind,
    bool Enabled,
    bool Administrator,
    AuthSource AuthSource,
    string? ExternalId,
    string? ExternalProvider,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidUntil,
    IReadOnlySet<ClientKind> AllowedClients,
    IReadOnlyList<string> AllowedWorkstations,
    SessionPolicy SessionPolicy,
    MfaPolicy Mfa,
    DateTimeOffset? PasswordChangedAt,
    bool MustChangePassword,
    DateTimeOffset? LastSignInAt,
    string? Notes,
    long Version);

/// <summary>Creation request payload for a new user account.</summary>
public sealed record NewUser(
    string Login,
    string DisplayName,
    string? Email = null,
    string? Phone = null,
    string Language = "en",
    string? TimeZone = null,
    UserKind Kind = UserKind.Person,
    bool Enabled = true,
    bool Administrator = false,
    AuthSource AuthSource = AuthSource.Local,
    string? ExternalId = null,
    string? ExternalProvider = null,
    DateTimeOffset? ValidFrom = null,
    DateTimeOffset? ValidUntil = null,
    IReadOnlySet<ClientKind>? AllowedClients = null,
    IReadOnlyList<string>? AllowedWorkstations = null,
    SessionPolicy? SessionPolicy = null,
    MfaPolicy Mfa = MfaPolicy.Inherit,
    bool MustChangePassword = false,
    string? Notes = null);

/// <summary>Update request payload for an existing user account.</summary>
public sealed record UserUpdate(
    string? DisplayName = null,
    string? Email = null,
    string? Phone = null,
    string? Language = null,
    string? TimeZone = null,
    UserKind? Kind = null,
    bool? Enabled = null,
    bool? Administrator = null,
    AuthSource? AuthSource = null,
    string? ExternalId = null,
    string? ExternalProvider = null,
    DateTimeOffset? ValidFrom = null,
    DateTimeOffset? ValidUntil = null,
    IReadOnlySet<ClientKind>? AllowedClients = null,
    IReadOnlyList<string>? AllowedWorkstations = null,
    SessionPolicy? SessionPolicy = null,
    MfaPolicy? Mfa = null,
    string? Notes = null,
    UserClearFields Clear = UserClearFields.None);

/// <summary>
/// Optional fields a <see cref="UserUpdate"/> empties (a <see langword="null"/> field of the update keeps its value): the
/// API's <c>PATCH /users/{id}</c> maps a JSON <c>null</c> to these.
/// </summary>
[Flags]
public enum UserClearFields
{
    /// <summary>Nothing is cleared.</summary>
    None = 0,

    /// <summary>The e-mail address.</summary>
    Email = 1,

    /// <summary>The phone number.</summary>
    Phone = 2,

    /// <summary>The time zone (the site's applies).</summary>
    TimeZone = 4,

    /// <summary>The start of validity.</summary>
    ValidFrom = 8,

    /// <summary>The end of validity.</summary>
    ValidUntil = 16,
}

/// <summary>Query filters for searching users.</summary>
public sealed record UserQuery(
    string? Text = null,
    UserKind? Kind = null,
    bool? Enabled = null,
    AuthSource? AuthSource = null,
    bool? Administrator = null);

/// <summary>Event raised when a user account is created, updated, or deleted.</summary>
public sealed class UserChangedEventArgs : EventArgs
{
    /// <summary>The identifier of the changed user.</summary>
    public UserId UserId { get; }

    /// <summary>The type of change.</summary>
    public string ChangeType { get; }

    /// <summary>Creates a new instance of <see cref="UserChangedEventArgs"/>.</summary>
    public UserChangedEventArgs(UserId userId, string changeType)
    {
        UserId = userId;
        ChangeType = changeType;
    }
}
