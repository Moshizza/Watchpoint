namespace Watchpoint.Files.Contracts;

/// <summary>An opened file; dispose it to close the stream.</summary>
/// <param name="Info">The file.</param>
/// <param name="Stream">The requested bytes.</param>
/// <param name="Offset">The first byte of <paramref name="Stream"/> in the file.</param>
/// <param name="Length">The number of bytes of <paramref name="Stream"/>.</param>
public sealed record FileContent(FileInfo Info, Stream Stream, long Offset, long Length) : IAsyncDisposable
{
    /// <inheritdoc />
    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}
