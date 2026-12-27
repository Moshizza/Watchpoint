using Watchpoint.Kernel.Ids;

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

    /// <summary>Gets the files that at most one node has, though every node is to have them; <see langword="null"/> on a single node.</summary>
    public long? CopiesAlone { get; init; }

    /// <summary>Gets the files that stay on one node because of their size.</summary>
    public long CopiesLeftOut { get; init; }

    /// <summary>Gets the contents on the disks that belong to no file, over all nodes.</summary>
    public long Unknown { get; init; }

    /// <summary>Gets the time from which the first of them is removed.</summary>
    public DateTimeOffset? UnknownUntil { get; init; }

    /// <summary>Gets the nodes that have not removed deleted content when it was due.</summary>
    public IReadOnlyList<OpenPurges> OpenPurges { get; init; } = [];
}

/// <summary>Deleted content that is still on a node.</summary>
/// <param name="Node">The node.</param>
/// <param name="Contents">How many contents.</param>
public sealed record OpenPurges(NodeId Node, long Contents);

/// <summary>Usage of one category.</summary>
/// <param name="Category">The code.</param>
/// <param name="UsedBytes">The bytes of its files.</param>
/// <param name="QuotaBytes">The quota, or <see langword="null"/>.</param>
public sealed record FileUsage(string Category, long UsedBytes, long? QuotaBytes);
