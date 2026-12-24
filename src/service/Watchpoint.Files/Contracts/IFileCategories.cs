namespace Watchpoint.Files.Contracts;

/// <summary>The registered categories; modules register theirs at start-up.</summary>
public interface IFileCategories
{
    /// <summary>Registers a category.</summary>
    /// <param name="category">The category.</param>
    /// <exception cref="InvalidOperationException">The code is already registered.</exception>
    void Register(FileCategory category);

    /// <summary>Finds a category.</summary>
    /// <param name="code">The code.</param>
    /// <returns>The category, or <see langword="null"/>.</returns>
    FileCategory? Find(string code);
}
