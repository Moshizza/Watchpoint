using Watchpoint.Kernel.Ids;

namespace Watchpoint.Rights.Contracts.RightsCopy;

/// <summary>What the rights-copy tool copies from the source user (spec RGT §8).</summary>
[Flags]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Name fixed by spec RGT §8.")]
public enum CopyWhat
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>The right grants.</summary>
    Grants = 1,

    /// <summary>The allowed client kinds.</summary>
    ClientAccess = 2,

    /// <summary>The allowed workstations.</summary>
    Workstations = 4,

    /// <summary>The session policy.</summary>
    SessionPolicy = 8,

    /// <summary>The user group memberships.</summary>
    GroupMemberships = 16,

    /// <summary>Notification subscriptions (M5; ignored until NOT exists).</summary>
    NotificationSubscriptions = 32,

    /// <summary>The language.</summary>
    Language = 64,

    /// <summary>The MFA policy.</summary>
    MfaPolicy = 128,
}

/// <summary>How copied rights combine with the target's own (spec RGT §8.1 step 4).</summary>
public enum CopyMode
{
    /// <summary>The target gets the source's rights (manual grants kept per <see cref="CopyExclusions.KeepManualGrantsFor"/>).</summary>
    Replace,

    /// <summary>The target keeps its rights and gains the source's.</summary>
    Merge,

    /// <summary>The target loses the rights identical to the source's.</summary>
    Remove,
}

/// <summary>The kind of id a scope mapping replaces.</summary>
public enum ScopeEntityKind
{
    /// <summary>A location (location subtrees).</summary>
    Location,

    /// <summary>A server.</summary>
    Server,

    /// <summary>A device.</summary>
    Device,

    /// <summary>A tag (any and exclude lists).</summary>
    Tag,
}

/// <summary>Replaces an id in the copied scopes, e.g. Building A → Building B (spec RGT §8.1 step 2).</summary>
/// <param name="Kind">What the ids are.</param>
/// <param name="From">The source's id.</param>
/// <param name="To">The id the targets get.</param>
public sealed record ScopeMapping(ScopeEntityKind Kind, Guid From, Guid To);

/// <summary>Targets and grants left out of a copy (spec RGT §8).</summary>
/// <param name="SkipAdministrators">Administrators are not changed.</param>
/// <param name="SkipDisabled">Disabled users are not changed.</param>
/// <param name="KeepManualGrantsFor">In Replace mode, the target's manual grants matching these patterns are kept.</param>
public sealed record CopyExclusions(bool SkipAdministrators = true, bool SkipDisabled = true, IReadOnlyList<PermissionCode>? KeepManualGrantsFor = null)
{
    /// <summary>Gets the default exclusions (administrators and disabled users skipped).</summary>
    public static CopyExclusions Default { get; } = new();
}

/// <summary>A rights-copy request (spec RGT §8).</summary>
/// <param name="Source">The user (often a template user) copied from.</param>
/// <param name="TargetUsers">Target users.</param>
/// <param name="TargetGroups">Target groups (their current members).</param>
/// <param name="What">What is copied.</param>
/// <param name="Mode">How it combines with the targets' own rights.</param>
/// <param name="ScopeTranslation">Id replacements in the copied scopes.</param>
/// <param name="Exclusions">Targets and grants left out.</param>
/// <param name="Reason">Why (shown in the history).</param>
public sealed record CopyRequest(UserId Source, IReadOnlyList<UserId> TargetUsers, IReadOnlyList<UserGroupId> TargetGroups, CopyWhat What, CopyMode Mode,
    IReadOnlyList<ScopeMapping> ScopeTranslation, CopyExclusions Exclusions, string? Reason);

/// <summary>A filter on the rights-copy history, newest first.</summary>
/// <param name="User">Operations whose source or targets include this user.</param>
/// <param name="Actor">Operations run by this user.</param>
/// <param name="From">At or after.</param>
/// <param name="To">Before.</param>
public sealed record CopyHistoryQuery(UserId? User = null, UserId? Actor = null, DateTimeOffset? From = null, DateTimeOffset? To = null);
