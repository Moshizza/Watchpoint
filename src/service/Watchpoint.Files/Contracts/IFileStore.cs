using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Contracts;

/// <summary>Stores and reads files (spec FIL §4). Callers check the user's rights before they call.</summary>
public interface IFileStore
{
    /// <summary>Checks and stores a file.</summary>
    /// <param name="file">What it is.</param>
    /// <param name="content">The bytes, read once.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The stored file.</returns>
    Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct);

    /// <summary>Reads the metadata.</summary>
    /// <param name="id">The file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The metadata.</returns>
    Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct);

    /// <summary>Opens the content.</summary>
    /// <param name="id">The file.</param>
    /// <param name="range">A part, or <see langword="null"/> for everything.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The content.</returns>
    Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct);

    /// <summary>Soft deletes a file that nothing references; its content goes after seven days.</summary>
    /// <param name="id">The file.</param>
    /// <param name="reason">Why, for the log.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct);

    /// <summary>Makes a second file with the same content in another category.</summary>
    /// <param name="id">The source.</param>
    /// <param name="targetCategory">The category of the copy.</param>
    /// <param name="newName">The name of the copy; <see langword="null"/> to keep it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The copy.</returns>
    Task<Result<FileInfo>> CopyAsync(FileId id, string targetCategory, string? newName, CancellationToken ct);

    /// <summary>
    /// The available files of a category, newest first. For a module that offers its own files to choose from: it gives a
    /// caller only those the caller may read (its <see cref="IFileAccessPolicy"/>).
    /// </summary>
    /// <param name="category">The category code.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The files; none for a category that is not registered.</returns>
    Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct);
}
