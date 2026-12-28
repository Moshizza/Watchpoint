using Microsoft.AspNetCore.Http;

namespace Watchpoint.Testing.Api;

/// <summary>Holds a JSON answer back until it was compared with its type; everything else (files, streams, live connections) goes through at once.</summary>
internal sealed class AnswerStream(HttpContext http, Stream real) : Stream
{
    private readonly MemoryStream _held = new();
    private bool? _holds;

    public ReadOnlyMemory<byte> Held => _held.GetBuffer().AsMemory(0, (int)_held.Length);

    /// <summary>Gets a value indicating whether something else than JSON was sent.</summary>
    public bool Passed => _holds == false;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    private Stream Target
    {
        get
        {
            _holds ??= http.Response.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true;
            return _holds.Value ? _held : real;
        }
    }

    public Task SendAsync() => _held.Length == 0 ? Task.CompletedTask : real.WriteAsync(Held, http.RequestAborted).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => Target.Write(buffer, offset, count);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Target.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => Target.WriteAsync(buffer, cancellationToken);

    public override void Flush()
    {
        if (_holds != true)
        {
            real.Flush();
        }
    }

    // A stream sends its headers with a flush before its first byte.
    public override Task FlushAsync(CancellationToken cancellationToken) => _holds == true ? Task.CompletedTask : real.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _held.Dispose();
        }

        base.Dispose(disposing);
    }
}
