namespace Watchpoint.Configuration.Contracts;

/// <summary>A file a configuration document uses (CFG §4).</summary>
/// <param name="File">The file.</param>
/// <param name="Category">The file category it must be of; a file of another category is not referenced.</param>
/// <param name="Role">What the file is to the document.</param>
public sealed record ConfigFileUse(Guid File, string Category, string? Role = null);
