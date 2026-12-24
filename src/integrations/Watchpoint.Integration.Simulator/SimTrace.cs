using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Sdk.Logging;

namespace Watchpoint.Integration.Simulator;

/// <summary>
/// The protocol trace of the simulator (INT §10): what goes to and comes from the site, as messages on the remote link and as calls
/// and reports of the embedded one. The token is masked. Nothing is formatted while the trace is off.
/// </summary>
internal sealed class SimTrace(ILogger logger, string? token)
{
    public bool Enabled => logger.IsEnabled(LogLevel.Trace);

    public void Sent(string peer, ReadOnlySpan<byte> message) => Write("SENT", peer, message);

    public void Received(string peer, ReadOnlySpan<byte> message) => Write("RECEIVED", peer, message);

    public void Sent(string peer, object message)
    {
        if (Enabled)
        {
            Write("SENT", peer, JsonSerializer.SerializeToUtf8Bytes(message));
        }
    }

    public void Received(string peer, object message)
    {
        if (Enabled)
        {
            Write("RECEIVED", peer, JsonSerializer.SerializeToUtf8Bytes(message));
        }
    }

    private void Write(string direction, string peer, ReadOnlySpan<byte> message)
    {
        if (!Enabled)
        {
            return;
        }

        var excerpt = string.IsNullOrEmpty(token)
            ? RedactionExtensions.Excerpt(message)
            : RedactionExtensions.Excerpt(message, Mask, Encoding.UTF8.GetByteCount(JsonEncodedText.Encode(token).Value));
        logger.LogProtocolTrace(true, direction, peer + ", " + excerpt);
    }

    // As typed, and as a JSON message writes it.
    private string Mask(string text) => text.Replace(JsonEncodedText.Encode(token!).Value, "***", StringComparison.Ordinal)
        .Replace(token!, "***", StringComparison.Ordinal);
}
