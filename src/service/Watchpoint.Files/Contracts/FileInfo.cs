using Watchpoint.Kernel.Ids;

namespace Watchpoint.Files.Contracts;

/// <summary>The metadata of a stored file.</summary>
/// <param name="Id">The file.</param>
/// <param name="Name">The display name; never a path on disk.</param>
/// <param name="ContentType">The media type, checked against the bytes.</param>
/// <param name="Size">The size in bytes.</param>
/// <param name="Sha256">The lower-case hexadecimal SHA-256 of the content.</param>
/// <param name="Category">The category.</param>
/// <param name="CreatedBy">The user who stored it, if any.</param>
/// <param name="CreatedByModule">The module that stored it, if any.</param>
/// <param name="CreatedAt">When it was stored.</param>
/// <param name="ExpiresAt">When retention removes it, if ever.</param>
/// <param name="Metadata">At most 20 entries.</param>
/// <param name="State">The state.</param>
public sealed record FileInfo(FileId Id, string Name, string ContentType, long Size, string Sha256, FileCategory Category,
    UserId? CreatedBy, string? CreatedByModule, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt,
    IReadOnlyDictionary<string, string> Metadata, FileState State);
