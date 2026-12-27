using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Video;

/// <summary>What a client says and hears on the connection of a stream (VID §6).</summary>
internal static class MediaClient
{
    private const string Codecs = "avc1.640029,avc1.64002A,avc1.640033,hvc1.1.6.L153.B0,mp4a.40.2";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Task SendAsync(ClientWebSocket viewer, string type, string value) =>
        viewer.SendAsync(Encoding.UTF8.GetBytes(new JsonObject { ["type"] = type, ["value"] = value }.ToJsonString()), WebSocketMessageType.Text, true, Ct);

    /// <summary>Asks for the media through the connection and reads the start of the film and some pictures.</summary>
    public static async Task<int> PlayAsync(ClientWebSocket viewer)
    {
        await SendAsync(viewer, "mse", Codecs);
        var bytes = 0;
        for (var parts = 0; parts < 5;)
        {
            var (type, data) = await ReadAsync(viewer);
            if (type == WebSocketMessageType.Text)
            {
                JsonNode.Parse(data)!["type"]!.GetValue<string>().ShouldBe("mse", Encoding.UTF8.GetString(data));
                continue;
            }

            if (parts++ == 0)
            {
                Encoding.ASCII.GetString(data, 4, 4).ShouldBe("ftyp");
            }

            bytes += data.Length;
        }

        return bytes;
    }

    public static async Task<(WebSocketMessageType Type, byte[] Data)> ReadAsync(ClientWebSocket viewer)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        late.CancelAfter(TestTimeouts.Default);
        using var message = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var part = await viewer.ReceiveAsync(buffer, late.Token);
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
            {
                return (part.MessageType, message.ToArray());
            }
        }
    }
}
