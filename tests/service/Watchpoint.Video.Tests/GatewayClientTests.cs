using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Proxy;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>What the node asks of go2rtc over its socket (VID §4). The answers are those of version 1.11.0.</summary>
public sealed class GatewayClientTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("wpv").FullName;
    private readonly List<string> _asked = [];
    private RequestDelegate _answer = _ => Task.CompletedTask;
    private WebApplication? _server;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Socket => Path.Combine(_folder, "g.sock");

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(Socket));
        _server = builder.Build();
        _server.UseWebSockets();
        _server.Run(async http =>
        {
            _asked.Add($"{http.Request.Method} {http.Request.Path}{Uri.UnescapeDataString(http.Request.QueryString.Value!)}");
            if (http.Request.Headers.Authorization != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("watchpoint:secret")))
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await _answer(http);
        });
        await _server.StartAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _server!.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task VID_U_003_Streams_are_added_and_removed()
    {
        using var client = Client();

        (await client.PutStreamAsync("abc", "rtsp://u:p%40@10.0.0.5/live?a=1&b=2#backchannel=0", Ct)).IsSuccess.ShouldBeTrue();
        _answer = http =>
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return http.Response.WriteAsync("yaml: no such key", http.RequestAborted);
        };
        (await client.DeleteStreamAsync("abc", Ct)).IsSuccess.ShouldBeTrue("go2rtc has forgotten the stream and complains about its configuration");

        // PATCH: go2rtc writes what it gets with PUT into its configuration file, password included.
        _asked.ShouldBe(["PATCH /api/streams?name=abc&src=rtsp://u:p%40@10.0.0.5/live?a=1&b=2#backchannel=0", "DELETE /api/streams?src=abc"]);
    }

    [Fact]
    public async Task VID_U_003_A_refusal_does_not_repeat_the_source()
    {
        using var client = Client();
        _answer = http =>
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return http.Response.WriteAsync("unsupported scheme: rtsp://u:S3cret@10.0.0.5", http.RequestAborted);
        };

        var refused = await client.PutStreamAsync("abc", "rtsp://u:S3cret@10.0.0.5", Ct);

        refused.Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);
        refused.Error.ToString().ShouldNotContain("S3cret");
    }

    [Fact]
    public async Task VID_U_003_Who_watches_and_which_version()
    {
        using var client = Client();
        _answer = http => http.Response.WriteAsync(http.Request.Path == "/api"
            ? """{"config_path":"x","version":"1.11.0"}"""
            : """{"a":{"producers":[{"url":"rtsp://x"}],"consumers":[{"id":1,"user_agent":"wp-viewer-1"},{"id":2}]},"b":{"producers":null,"consumers":null}}""", http.RequestAborted);

        (await client.VersionAsync(Ct)).ShouldBe("1.11.0");
        (await client.ConsumersAsync(Ct)).ShouldBe(["wp-viewer-1", string.Empty]);
    }

    [Fact]
    public async Task VID_U_125_A_picture_of_a_stream_is_read_up_to_its_limit()
    {
        using var client = Client();
        _answer = http => http.Response.Body.WriteAsync(new byte[1000], http.RequestAborted).AsTask();
        (await client.FrameAsync("abc", 1000, Ct)).Value.Length.ShouldBe(1000);
        (await client.FrameAsync("abc", 999, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.PictureTooLarge);
        _asked[0].ShouldBe("GET /api/frame.jpeg?src=abc");

        _answer = http =>
        {
            http.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return http.Response.WriteAsync("streams: rtsp://u:S3cret@10.0.0.5: timeout", http.RequestAborted);
        };
        var failed = (await client.FrameAsync("abc", 1000, Ct)).Error;
        (failed.Code.Value, failed.ToString().Contains("S3cret", StringComparison.Ordinal)).ShouldBe((VideoProviderErrors.SourceFailed, false));
        using var nobody = new GatewayClient(Path.Combine(_folder, "none.sock"), "secret", TimeProvider.System);
        (await nobody.FrameAsync("abc", 1000, Ct)).Error.Code.Value.ShouldBe(VideoErrors.GatewayUnavailable);
    }

    [Theory]
    [InlineData("nobody listens")]
    [InlineData("wrong password")]
    [InlineData("no json")]
    public async Task VID_U_003_A_gateway_that_does_not_answer_is_not_there(string why)
    {
        using var client = why == "nobody listens" ? new GatewayClient(Path.Combine(_folder, "none.sock"), "secret", TimeProvider.System) : Client(why == "wrong password" ? "guess" : "secret");
        _answer = http => http.Response.WriteAsync("<html>", http.RequestAborted);

        (await client.VersionAsync(Ct)).ShouldBeNull();
        (await client.ConsumersAsync(Ct)).ShouldBeNull();
        if (why == "nobody listens")
        {
            (await client.PutStreamAsync("abc", "rtsp://10.0.0.5", Ct)).Error.Code.Value.ShouldBe(VideoErrors.GatewayUnavailable);
            await Should.ThrowAsync<WebSocketException>(() => client.OpenAsync("abc", "me", Ct));
        }
    }

    [Fact]
    public async Task VID_U_010_The_signalling_opens_under_the_name_of_the_viewer()
    {
        using var client = Client();
        string? agent = null;
        _answer = async http =>
        {
            agent = http.Request.Headers.UserAgent;
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            await socket.SendAsync(new SignalMessage("mse", "x").ToBytes(), WebSocketMessageType.Text, true, http.RequestAborted);
        };

        using var opened = await client.OpenAsync("abc", "wp-viewer-7", Ct);

        SignalMessage.Read(await SocketPair.ReadAsync(opened)).ShouldBe(new SignalMessage("mse", "x"));
        agent.ShouldBe("wp-viewer-7");
        _asked.ShouldBe(["GET /api/ws?src=abc"]);
    }

    private GatewayClient Client(string password = "secret") => new(Socket, password, TimeProvider.System);
}
