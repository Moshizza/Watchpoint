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
/// <param name="InitialReference">A reference added with the file; its <see cref="FileRef.File"/> is ignored.</param>
public sealed record NewFile(string Name, string? ContentType, string Category, UserId? CreatedBy, string? CreatedByModule,
    TimeSpan? Retention = null, IReadOnlyDictionary<string, string>? Metadata = null, FileRef? InitialReference = null);
