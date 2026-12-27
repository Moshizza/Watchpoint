using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Contracts;

/// <summary>
/// Who may do what with the files of one category (spec FIL §6.1): decided from the file and the entities that use it, not from
/// a general permission. A category without a policy refuses everyone.
/// </summary>
public interface IFileAccessPolicy
{
    /// <summary>The category code.</summary>
    string Category { get; }

    /// <summary>Whether the user may store a file for this entity.</summary>
    /// <param name="target">The entity the file is for, or <see langword="null"/> when the upload names none.</param>
    /// <param name="user">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="true"/> when allowed.</returns>
    ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct);

    /// <summary>Why an upload of somebody who may store files for the entity is refused now, e.g. too many of them. Asked after <see cref="CanUploadAsync"/>.</summary>
    /// <param name="target">The entity the file is for, or <see langword="null"/> when the upload names none.</param>
    /// <param name="user">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The reason, or <see langword="null"/> when nothing is against it.</returns>
    ValueTask<Error?> RefuseUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult<Error?>(null);

    /// <summary>
    /// Whether the user may store a file of the category that comes with something else, e.g. a configuration bundle of another site. Who may
    /// upload may, unless the category says otherwise.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="true"/> when allowed.</returns>
    ValueTask<bool> CanImportAsync(ICurrentUser user, CancellationToken ct) => CanUploadAsync(null, user, ct);

    /// <summary>Whether the user may see and download the file.</summary>
    /// <param name="file">The file.</param>
    /// <param name="references">The entities that use it.</param>
    /// <param name="user">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="true"/> when allowed.</returns>
    ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct);

    /// <summary>Whether the user may delete the file.</summary>
    /// <param name="file">The file.</param>
    /// <param name="references">The entities that use it.</param>
    /// <param name="user">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="true"/> when allowed.</returns>
    ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct);
}

/// <summary>The entity an upload is for.</summary>
/// <param name="OwnerModule">The module of the entity.</param>
/// <param name="EntityType">The entity type.</param>
/// <param name="EntityId">The entity.</param>
/// <param name="Role">What the file is to it.</param>
public sealed record UploadTarget(string OwnerModule, string EntityType, Guid EntityId, string? Role = null);
