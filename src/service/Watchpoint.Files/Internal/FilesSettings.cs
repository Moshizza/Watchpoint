using Watchpoint.Kernel.Ids;

namespace Watchpoint.Files.Internal;

/// <summary>Settings of the file store (spec FIL §10).</summary>
/// <param name="Directory">Where blobs are (<c>Paths:Files</c>).</param>
/// <param name="Node">This node.</param>
/// <param name="MinFreeBytes">Free space that uploads leave on the volume.</param>
/// <param name="Quotas">Quota overrides by category code.</param>
/// <param name="AcceptOnScanError">Keep a user's upload when the scanner fails.</param>
/// <param name="Grace">How long a file without a reference is kept; a day when <see langword="null"/>.</param>
internal sealed record FilesSettings(string Directory, NodeId Node, long MinFreeBytes, IReadOnlyDictionary<string, long> Quotas, bool AcceptOnScanError = false,
    TimeSpan? Grace = null)
{
    /// <summary>How long a file without a reference is kept.</summary>
    public TimeSpan UnreferencedGrace => Grace ?? TimeSpan.FromHours(24);

    public const long DefaultMinFreeBytes = 5L * 1024 * 1024 * 1024;
}
