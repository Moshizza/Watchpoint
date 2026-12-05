using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Rights.Contracts.RightsCopy;

/// <summary>How two users' grants for one permission compare.</summary>
public enum ComparisonKind
{
    /// <summary>Only the first user holds it.</summary>
    OnlyInA,

    /// <summary>Only the second user holds it.</summary>
    OnlyInB,

    /// <summary>Both hold it with other scopes, constraints or schedules.</summary>
    Different,

    /// <summary>Both hold identical grants.</summary>
    Identical,
}

/// <summary>One permission in a comparison.</summary>
/// <param name="Permission">The permission code or pattern.</param>
/// <param name="Kind">How it compares.</param>
/// <param name="A">The first user's grants for it.</param>
/// <param name="B">The second user's grants for it.</param>
public sealed record PermissionComparison(PermissionCode Permission, ComparisonKind Kind, IReadOnlyList<RightGrant> A, IReadOnlyList<RightGrant> B);

/// <summary>The permissions of one family in a comparison.</summary>
/// <param name="Family">The family (<c>operation.alarms</c>…; <c>*</c> for patterns spanning families).</param>
/// <param name="Permissions">The permissions, by code.</param>
public sealed record FamilyComparison(string Family, IReadOnlyList<PermissionComparison> Permissions);

/// <summary>The comparison of two users (spec RGT §8.2).</summary>
/// <param name="A">The first user.</param>
/// <param name="B">The second user.</param>
/// <param name="Families">The grants grouped by permission family.</param>
/// <param name="Fields">The field differences (<see cref="FieldDiff.Before"/> = A, <see cref="FieldDiff.After"/> = B).</param>
public sealed record UserComparison(UserId A, UserId B, IReadOnlyList<FamilyComparison> Families, IReadOnlyList<FieldDiff> Fields);

/// <summary>The rights-copy tool (spec RGT §8): preview, apply (through CFG), undo, re-apply, history, compare.</summary>
public interface IRightsCopyService
{
    /// <summary>Computes what a copy would do; nothing changes.</summary>
    /// <param name="request">The request.</param>
    /// <param name="actor">Who copies (<c>config.rights.edit</c>; grants they could not give are skipped).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The preview (valid 15 minutes), or <c>rights.copy.too_many_targets</c>, <c>common.forbidden</c>, <c>rights.copy.source_unknown</c>.</returns>
    Task<Result<CopyPreview>> PreviewAsync(CopyRequest request, UserId actor, CancellationToken ct);

    /// <summary>Applies a fresh preview as one configuration version.</summary>
    /// <param name="previewId">The preview.</param>
    /// <param name="actor">Who applies (the actor of the preview).</param>
    /// <param name="reason">Why (overrides the request's reason when given).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The operation, or <c>rights.copy.preview_expired</c>, <c>rights.copy.stale_preview</c>, <c>config.approval.required</c> (waiting for approval, args <c>draftId</c>)….</returns>
    Task<Result<CopyOperation>> ApplyAsync(Guid previewId, UserId actor, string? reason, CancellationToken ct);

    /// <summary>Undoes an operation: its targets get back the grants they had before it, as one new configuration version.</summary>
    /// <param name="operationId">The operation.</param>
    /// <param name="actor">Who undoes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The undo operation, or <c>rights.copy.undo_conflict</c> when a target changed since (args <c>users</c>).</returns>
    Task<Result<CopyOperation>> UndoAsync(Guid operationId, UserId actor, CancellationToken ct);

    /// <summary>A new preview from an operation's request, with the source's current rights.</summary>
    /// <param name="operationId">The operation.</param>
    /// <param name="actor">Who copies.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The preview.</returns>
    Task<Result<CopyPreview>> PreviewReapplyAsync(Guid operationId, UserId actor, CancellationToken ct);

    /// <summary>Lists the operations, newest first.</summary>
    /// <param name="query">The filter.</param>
    /// <param name="page">The page (offset cursor).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The page.</returns>
    Task<Page<CopyOperation>> HistoryAsync(CopyHistoryQuery query, PageRequest page, CancellationToken ct);

    /// <summary>Compares the rights and fields of two users.</summary>
    /// <param name="a">The first user.</param>
    /// <param name="b">The second user.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The comparison, or <c>rights.copy.source_unknown</c> for an unknown user.</returns>
    Task<Result<UserComparison>> CompareAsync(UserId a, UserId b, CancellationToken ct);
}
