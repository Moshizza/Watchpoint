using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Rights.Contracts.RightsCopy;

/// <summary>Whether a target is changed by the copy.</summary>
public enum TargetStatus
{
    /// <summary>The target is changed (possibly with no difference).</summary>
    Included,

    /// <summary>The target is left alone (see <see cref="TargetPreview.SkipReason"/>).</summary>
    Skipped,
}

/// <summary>How a grant or field changes.</summary>
public enum DiffKind
{
    /// <summary>Gained.</summary>
    Added,

    /// <summary>Lost.</summary>
    Removed,

    /// <summary>Same identity part, other value.</summary>
    Changed,
}

/// <summary>A grant gained, lost or changed by a target.</summary>
/// <param name="Kind">The change.</param>
/// <param name="Before">The grant before (removed, changed).</param>
/// <param name="After">The grant after (added, changed).</param>
public sealed record GrantDiff(DiffKind Kind, RightGrant? Before, RightGrant? After);

/// <summary>A user field changed by the copy (client access, workstations, session policy, group memberships, language, MFA policy).</summary>
/// <param name="Field">The field: <c>clientAccess</c>, <c>workstations</c>, <c>sessionPolicy</c>, <c>groups</c>, <c>language</c>, <c>mfaPolicy</c>.</param>
/// <param name="Before">The value before, as text (sets sorted and joined with <c>,</c>).</param>
/// <param name="After">The value after, as text.</param>
public sealed record FieldDiff(string Field, string? Before, string? After);

/// <summary>A source grant a target does not get.</summary>
/// <param name="Grant">The (translated) grant.</param>
/// <param name="ReasonCode"><c>rights.copy.actor_lacks_permission</c> or <c>rights.copy.scope_not_translatable</c>.</param>
public sealed record SkippedGrant(RightGrant Grant, string ReasonCode);

/// <summary>What the copy does to one target.</summary>
/// <param name="User">The target.</param>
/// <param name="DisplayName">Its display name.</param>
/// <param name="Status">Included or skipped.</param>
/// <param name="SkipReason">Why it is skipped: <c>rights.copy.target_administrator</c>, <c>rights.copy.target_disabled</c>, <c>rights.self_change_forbidden</c>, <c>rights.copy.target_is_source</c>, <c>rights.copy.target_unknown</c>.</param>
/// <param name="Grants">The grant changes.</param>
/// <param name="Fields">The field changes.</param>
/// <param name="SkippedGrants">The source grants the target does not get.</param>
public sealed record TargetPreview(UserId User, string DisplayName, TargetStatus Status, string? SkipReason, IReadOnlyList<GrantDiff> Grants,
    IReadOnlyList<FieldDiff> Fields, IReadOnlyList<SkippedGrant> SkippedGrants)
{
    /// <summary>Gets a value indicating whether the target changes at all.</summary>
    public bool HasChanges => Status == TargetStatus.Included && (Grants.Count > 0 || Fields.Count > 0);
}

/// <summary>The preview of a copy (spec RGT §8): valid for 15 minutes, applied by id.</summary>
/// <param name="PreviewId">The id to apply it with.</param>
/// <param name="Request">The request.</param>
/// <param name="Targets">One item per resolved target.</param>
/// <param name="TotalAdded">Grants added over all targets.</param>
/// <param name="TotalRemoved">Grants removed over all targets.</param>
/// <param name="TotalChanged">Grants changed over all targets.</param>
/// <param name="Warnings">Plain-language warnings (codes <c>rights.copy.warning.*</c>).</param>
public sealed record CopyPreview(Guid PreviewId, CopyRequest Request, IReadOnlyList<TargetPreview> Targets, int TotalAdded, int TotalRemoved, int TotalChanged,
    IReadOnlyList<Problem> Warnings);

/// <summary>An applied copy (spec RGT §8).</summary>
/// <param name="Id">The operation id (also in the <see cref="GrantSource.CopiedFrom"/> of the copied grants).</param>
/// <param name="Request">The request.</param>
/// <param name="Actor">Who applied it.</param>
/// <param name="At">When.</param>
/// <param name="ConfigVersion">The configuration version it was published as (0 when it waits for approval).</param>
/// <param name="Applied">The targets as applied.</param>
/// <param name="UndoneBy">The operation that undid it.</param>
/// <param name="UndoOf">The operation this one undoes.</param>
/// <param name="AwaitingDraft">The draft waiting for approval when the grants' type needs approval (<paramref name="ConfigVersion"/> is then 0).</param>
/// <param name="FieldFailures">
/// The user fields and group memberships that could not be written (after one retry on a version conflict); the grants are
/// published all the same. <see langword="null"/> or empty when every write succeeded.
/// </param>
public sealed record CopyOperation(Guid Id, CopyRequest Request, UserId Actor, DateTimeOffset At, long ConfigVersion, IReadOnlyList<TargetPreview> Applied,
    Guid? UndoneBy, Guid? UndoOf, DraftId? AwaitingDraft = null, IReadOnlyList<FieldWriteFailure>? FieldFailures = null);

/// <summary>A user-field or group-membership write of a copy that failed (spec RGT §8.1 step 7).</summary>
/// <param name="Kind">What was written: <c>user</c> (client access, workstations, session policy, language, MFA) or <c>group</c> (memberships).</param>
/// <param name="Id">The user or group id.</param>
/// <param name="Code">The error code of the failed write.</param>
public sealed record FieldWriteFailure(string Kind, Guid Id, string Code);
