using System.Data.Common;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Contracts;

/// <summary>Who uses which file (spec FIL §7). A file with no reference and no retention is collected.</summary>
public interface IFileReferences
{
    /// <summary>Adds a reference; adding it twice is not an error.</summary>
    /// <param name="reference">The reference.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    Task<Result> AddAsync(FileRef reference, CancellationToken ct);

    /// <summary>Removes a reference; a missing one is not an error.</summary>
    /// <param name="reference">The reference.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    Task<Result> RemoveAsync(FileRef reference, CancellationToken ct);

    /// <summary>Replaces all references of an entity.</summary>
    /// <param name="ownerModule">The module.</param>
    /// <param name="entityType">The entity type.</param>
    /// <param name="entityId">The entity.</param>
    /// <param name="references">The new references, all of this entity.</param>
    /// <param name="connection">The caller's connection to the configuration store, or <see langword="null"/>.</param>
    /// <param name="transaction">The caller's transaction on <paramref name="connection"/>, or <see langword="null"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome; on failure nothing changed.</returns>
    Task<Result> ReplaceForEntityAsync(string ownerModule, string entityType, Guid entityId, IReadOnlyList<FileRef> references,
        DbConnection? connection, DbTransaction? transaction, CancellationToken ct);

    /// <summary>The references to a file.</summary>
    /// <param name="file">The file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The references.</returns>
    Task<IReadOnlyList<FileRef>> GetAsync(FileId file, CancellationToken ct);

    /// <summary>The available files an entity uses.</summary>
    /// <param name="ownerModule">The module.</param>
    /// <param name="entityType">The entity type.</param>
    /// <param name="entityId">The entity.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The files, each once.</returns>
    Task<IReadOnlyList<FileInfo>> FilesOfAsync(string ownerModule, string entityType, Guid entityId, CancellationToken ct);
}
