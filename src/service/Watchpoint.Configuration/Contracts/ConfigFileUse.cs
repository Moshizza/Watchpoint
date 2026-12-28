namespace Watchpoint.Configuration.Contracts;

/// <summary>A file a configuration document uses (CFG §4).</summary>
/// <param name="File">The file.</param>
/// <param name="Categories">The file categories it may be of; a file of another category is not referenced, exported or imported.</param>
/// <param name="Role">What the file is to the document.</param>
public sealed record ConfigFileUse(Guid File, IReadOnlyList<string> Categories, string? Role = null)
{
    /// <summary>A use that takes one category only.</summary>
    /// <param name="file">The file.</param>
    /// <param name="category">The file category it must be of.</param>
    /// <param name="role">What the file is to the document.</param>
    public ConfigFileUse(Guid file, string category, string? role = null)
        : this(file, [category], role)
    {
    }

    /// <summary>Whether a file of this category can be used so.</summary>
    /// <param name="category">The category the file has.</param>
    /// <returns>Whether it is one of <see cref="Categories"/>.</returns>
    public bool Takes(string category) => Categories.Contains(category, StringComparer.Ordinal);

    /// <summary>Two uses are the same when they name the same categories.</summary>
    /// <param name="other">The other use.</param>
    /// <returns>Whether they are the same.</returns>
    public bool Equals(ConfigFileUse? other) => other is not null && File == other.File && Role == other.Role && Categories.SequenceEqual(other.Categories, StringComparer.Ordinal);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(File, Role, Categories.Count);
}
