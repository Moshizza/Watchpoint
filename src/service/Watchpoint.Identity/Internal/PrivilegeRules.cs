using Watchpoint.Identity.Contracts;

namespace Watchpoint.Identity.Internal;

/// <summary>What an account may do and how it signs in: all that the rules U4, U5, U8 and U9 look at.</summary>
internal readonly record struct Privileges(bool Administrator, bool Enabled, UserKind Kind, AuthSource AuthSource, string? ExternalId, string? ExternalProvider)
{
    public static Privileges Of(User user) => new(user.Administrator, user.Enabled, user.Kind, user.AuthSource, user.ExternalId, user.ExternalProvider);
}

/// <summary>
/// Who may change whose privileges (spec IDN §4, U4, U5, U8, U9): the one place, for direct changes (<see cref="UserDirectory"/>) and for published
/// configuration (<see cref="Configuration.IdentityRules"/>).
/// </summary>
internal static class PrivilegeRules
{
    /// <summary>Whether an account acts as an administrator: one that is enabled and not deleted.</summary>
    public static bool ActsAsAdministrator(bool administrator, bool enabled, DateTimeOffset? deletedAt) => administrator && enabled && deletedAt is null;

    /// <summary>U4: whether a user would change their own administrator flag, enabled flag or kind.</summary>
    public static bool ChangesOwnStanding(Privileges before, Privileges after, bool self) =>
        self && (before.Administrator != after.Administrator || before.Enabled != after.Enabled || before.Kind != after.Kind);

    /// <summary>Whether a change needs an administrator: of a protected account (U8), to administrator (U5), or of how another user signs in (U9).</summary>
    public static bool ChangeNeedsAdministrator(Privileges before, Privileges after, bool self) => IsProtected(before) || after.Administrator
        || !self && (before.AuthSource != after.AuthSource || before.ExternalId != after.ExternalId || before.ExternalProvider != after.ExternalProvider);

    /// <summary>U11: whether an account would be a script user or a federation identity that may do everything, with nobody signing in.</summary>
    public static bool IsUnattendedAdministrator(UserKind kind, bool administrator) => administrator && (kind is UserKind.Script or UserKind.Federation);

    /// <summary>U8: administrators and the break-glass account are changed and deleted by administrators only.</summary>
    public static bool IsProtected(Privileges account) => account.Administrator || account.Kind == UserKind.BreakGlass;
}
