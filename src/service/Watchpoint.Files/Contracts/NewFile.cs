using Watchpoint.Kernel.Ids;

namespace Watchpoint.Files.Contracts;

/// <summary>A file to store.</summary>
/// <param name="Name">The display name.</param>
/// <param name="ContentType">The declared media type; <see langword="null"/> to take it from the bytes.</param>
/// <param name="Category">The category code.</param>
/// <param name="CreatedBy">The user, if a user stores it.</param>
/// <param name="CreatedByModule">The module, if a module stores it.</param>
/// <param name="Retention">Overrides the category's retention.</param>
/// <param name="Metadata">At most 20 entries.</param>
/// <param name="Generated">Watchpoint wrote these bytes itself (a report, an export): a PDF is not checked for scripts and a
/// scanner that fails does not refuse it. Never set it for anything a user or a device sent.</param>
/// <param name="InitialReference">A reference added with the file; its <see cref="FileRef.File"/> is ignored.</param>
/// <param name="ExpectedSha256">The SHA-256 the content must have, in hexadecimal; other content is refused (<c>files.upload.hash_mismatch</c>).</param>
public sealed record NewFile(string Name, string? ContentType, string Category, UserId? CreatedBy, string? CreatedByModule,
    TimeSpan? Retention = null, IReadOnlyDictionary<string, string>? Metadata = null, FileRef? InitialReference = null, bool Generated = false, string? ExpectedSha256 = null);
