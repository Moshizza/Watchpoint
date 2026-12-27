namespace Watchpoint.Files.Contracts;

/// <summary>Copies blobs between nodes (spec FIL §8); a single node does nothing.</summary>
public interface IFileReplicator
{
    /// <summary>Called after a file is stored.</summary>
    /// <param name="file">The file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    ValueTask OnStoredAsync(FileInfo file, CancellationToken ct);

    /// <summary>Gets a blob that is not on this node from another one.</summary>
    /// <param name="sha256">The content hash.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The bytes, which the store verifies, or <see langword="null"/> when no node has it or when it was put in its place already.</returns>
    ValueTask<Stream?> FetchMissingAsync(string sha256, CancellationToken ct);
}
