namespace Watchpoint.Files.Contracts;

/// <summary>Numbers for health and metrics.</summary>
public interface IFileStatistics
{
    /// <summary>Measures now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Usage per category and the files whose content failed the integrity check.</returns>
    Task<FilesStatistics> SampleAsync(CancellationToken ct);
}

/// <summary>What the file store holds.</summary>
/// <param name="Categories">Usage per registered category.</param>
/// <param name="IntegrityIssues">Files quarantined by the integrity check, and blobs it did not find.</param>
/// <param name="Problem">Why nothing is collected or checked on this node, as a health message key; <see langword="null"/> when all is well.</param>
public sealed record FilesStatistics(IReadOnlyList<FileUsage> Categories, int IntegrityIssues, string? Problem = null);

/// <summary>Usage of one category.</summary>
/// <param name="Category">The code.</param>
/// <param name="UsedBytes">The bytes of its files.</param>
/// <param name="QuotaBytes">The quota, or <see langword="null"/>.</param>
public sealed record FileUsage(string Category, long UsedBytes, long? QuotaBytes);
