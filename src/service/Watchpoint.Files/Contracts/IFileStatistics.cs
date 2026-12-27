namespace Watchpoint.Files.Contracts;

/// <summary>Numbers for health and metrics.</summary>
public interface IFileStatistics
{
    /// <summary>Gets how this node keeps copies of the site's files; <see langword="null"/> on a single node, which makes none.</summary>
    FileCopyState? Copies { get; }

    /// <summary>Measures now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Usage per category and the files whose content failed the integrity check.</returns>
    Task<FilesStatistics> SampleAsync(CancellationToken ct);
}

/// <summary>The copies this node keeps.</summary>
/// <param name="Problem">Why it takes none now, as a health message key; <see langword="null"/> when all is well.</param>
/// <param name="TooLarge">The files it lacks because they are larger than what can be on the way between the nodes.</param>
public sealed record FileCopyState(string? Problem, long TooLarge = 0);

/// <summary>What the file store holds.</summary>
/// <param name="Categories">Usage per registered category.</param>
/// <param name="IntegrityIssues">Files quarantined by the integrity check, and blobs it did not find.</param>
/// <param name="Problem">Why nothing is collected or checked on this node, as a health message key; <see langword="null"/> when all is well.</param>
public sealed record FilesStatistics(IReadOnlyList<FileUsage> Categories, int IntegrityIssues, string? Problem = null)
{
    /// <summary>Gets the copies that running nodes still lack; <see langword="null"/> on a single node, which makes none.</summary>
    public long? CopiesMissing { get; init; }
}

/// <summary>Usage of one category.</summary>
/// <param name="Category">The code.</param>
/// <param name="UsedBytes">The bytes of its files.</param>
/// <param name="QuotaBytes">The quota, or <see langword="null"/>.</param>
public sealed record FileUsage(string Category, long UsedBytes, long? QuotaBytes);
