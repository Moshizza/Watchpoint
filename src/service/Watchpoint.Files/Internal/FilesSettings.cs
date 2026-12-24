using Watchpoint.Kernel.Ids;

namespace Watchpoint.Files.Internal;

/// <summary>Settings of the file store (spec FIL §10).</summary>
/// <param name="Directory">Where blobs are (<c>Paths:Files</c>).</param>
/// <param name="Node">This node.</param>
/// <param name="MinFreeBytes">Free space that uploads leave on the volume.</param>
/// <param name="Quotas">Quota overrides by category code.</param>
internal sealed record FilesSettings(string Directory, NodeId Node, long MinFreeBytes, IReadOnlyDictionary<string, long> Quotas)
{
    public const long DefaultMinFreeBytes = 5L * 1024 * 1024 * 1024;
}
