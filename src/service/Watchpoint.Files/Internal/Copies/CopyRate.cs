using System.Security.Cryptography;

namespace Watchpoint.Files.Internal.Copies;

/// <summary>The most bytes a node reads for copies in a second, so that events and video keep the disk and the network.</summary>
internal sealed class CopyRate(long bytesPerSecond, TimeProvider time)
{
    private static readonly TimeSpan _worthWaiting = TimeSpan.FromMilliseconds(50);
    private DateTimeOffset _free = DateTimeOffset.MinValue;

    /// <summary>Counts <paramref name="bytes"/> and waits until they were due. One caller at a time.</summary>
    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        _free = (_free > now ? _free : now) + TimeSpan.FromSeconds((double)bytes / bytesPerSecond);
        if (_free - now >= _worthWaiting)
        {
            await Task.Delay(_free - now, time, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Reads <paramref name="inner"/> at the rate, and hashes what it reads.</summary>
internal sealed class CopyStream(Stream inner, CopyRate rate) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>The hash of what was read; ask once, at the end.</summary>
    public string Sha256() => Convert.ToHexStringLower(_hash.GetHashAndReset());

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _hash.AppendData(buffer.Span[..read]);
        await rate.WaitAsync(read, cancellationToken).ConfigureAwait(false);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
