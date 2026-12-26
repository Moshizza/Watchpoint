using System.Net.WebSockets;

namespace Watchpoint.Video.Internal.Proxy;

/// <summary>What the connections of clients have in common.</summary>
internal static class ClientSocket
{
    /// <summary>The close code when the node ends a connection; the reason is one of <see cref="EndReasons"/>.</summary>
    public const WebSocketCloseStatus Ended = (WebSocketCloseStatus)4000;

    /// <summary>Reads one message.</summary>
    /// <param name="socket">The connection.</param>
    /// <param name="buffer">Where it goes.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Its type and length; one more than the buffer when it is longer.</returns>
    public static async Task<(WebSocketMessageType Type, int Length)> ReceiveAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        while (true)
        {
            if (length == buffer.Length)
            {
                return (WebSocketMessageType.Text, buffer.Length + 1);
            }

            var result = await socket.ReceiveAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            length += result.Count;
            if (result.EndOfMessage || result.MessageType == WebSocketMessageType.Close)
            {
                return (result.MessageType, length);
            }
        }
    }
}
