using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Contracts;

/// <summary>
/// For a module that brings files from another site with something of its own (spec FIL §4). It stores them with
/// <see cref="IFileStore.PutAsync"/>, which checks them as an upload.
/// </summary>
public interface IFileTransfer
{
    /// <summary>Whether the user may store files of a category this way (<see cref="IFileAccessPolicy.CanImportAsync"/>).</summary>
    /// <param name="category">The category code.</param>
    /// <param name="user">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="true"/> when allowed; never for a category without a policy.</returns>
    ValueTask<bool> CanImportAsync(string category, ICurrentUser user, CancellationToken ct);

    /// <summary>Runs every check of <see cref="IFileStore.PutAsync"/> on the content but keeps nothing. The quota is not checked.</summary>
    /// <param name="file">What it is.</param>
    /// <param name="content">The bytes, read once.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The SHA-256 of what would be kept, which is not that of the content when a validator changes it (an SVG that is cleaned); or the refusal.</returns>
    Task<Result<string>> CheckAsync(NewFile file, Stream content, CancellationToken ct);

    /// <summary>
    /// A file of the category that has this content already, among those the user may read: that others have stored the same content is
    /// told to nobody.
    /// </summary>
    /// <param name="category">The category code.</param>
    /// <param name="sha256">The SHA-256 of the content as it is kept, in hexadecimal.</param>
    /// <param name="preferred">The file to choose when it is one of them; else the newest.</param>
    /// <param name="user">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The file, or <see langword="null"/>.</returns>
    Task<FileInfo?> FindSameAsync(string category, string sha256, FileId? preferred, ICurrentUser user, CancellationToken ct);

    /// <summary>Starts the time again that an unused file is kept (FIL §7), so that there is time to reference it.</summary>
    /// <param name="id">The file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome; <c>files.file.not_found</c> when it is gone.</returns>
    Task<Result> HoldAsync(FileId id, CancellationToken ct);
}
