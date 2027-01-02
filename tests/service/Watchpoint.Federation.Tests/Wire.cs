using System.Threading.Channels;
using Grpc.Core;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Tests;

/// <summary>One direction of a connection, without a network.</summary>
internal sealed class Wire : IAsyncStreamReader<Envelope>
{
    private readonly Channel<Envelope> _messages = Channel.CreateUnbounded<Envelope>();

    public Envelope Current { get; private set; } = new();

    public async Task<bool> MoveNext(CancellationToken cancellationToken)
    {
        if (!await _messages.Reader.WaitToReadAsync(cancellationToken) || !_messages.Reader.TryRead(out var message))
        {
            return false;
        }

        Current = message;
        return true;
    }

    /// <summary>A message as it comes out at the other end.</summary>
    public Task WriteAsync(Envelope message, CancellationToken ct) => _messages.Writer.TryWrite(Envelope.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(message)))
        ? Task.CompletedTask
        : throw new RpcException(new Status(StatusCode.Unavailable, "closed"));

    public void Close() => _messages.Writer.TryComplete();

    /// <summary>The next message that is not only a sign of life.</summary>
    public async Task<Envelope?> ReadAsync(CancellationToken ct)
    {
        while (await MoveNext(ct))
        {
            if (Current.BodyCase != Envelope.BodyOneofCase.Heartbeat)
            {
                return Current;
            }
        }

        return null;
    }
}
