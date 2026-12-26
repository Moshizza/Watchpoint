using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Video.Internal.Exports;

/// <summary>The file of a finished export, read from the connector part by part.</summary>
internal sealed class ExportContent(IVideoProvider provider, VideoExportHandle handle, long? size) : Stream
{
    private ReadOnlyMemory<byte> _part;
    private long _read;
    private bool _ended;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    /// <exception cref="ExportReadException">The connector gave no more, or less than it said there is.</exception>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_part.IsEmpty && !_ended && buffer.Length > 0)
        {
            if (!(await provider.ReadExportAsync(handle, _read, VideoExportStatus.MaxChunk, cancellationToken).ConfigureAwait(false)).TryGetValue(out _part, out var error))
            {
                throw new ExportReadException(error);
            }

            _read += _part.Length;
            _ended = _part.IsEmpty;
            if (size is { } all && (_ended ? _read != all : _read > all))
            {
                // Half a film that looks like a whole one is worse than none.
                throw new ExportReadException(VideoProviderErrors.SourceFailedError());
            }
        }

        var count = Math.Min(buffer.Length, _part.Length);
        _part[..count].CopyTo(buffer);
        _part = _part[count..];
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>The file of an export could not be read.</summary>
/// <param name="error">What the connector said.</param>
internal sealed class ExportReadException(Error error) : IOException(error.Code.Value)
{
    public Error Error => error;
}
