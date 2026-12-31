using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integration.Simulator.Tests;

/// <summary>A simulator server in which nothing happens: it opens the session, and then sends only the pings a test asks for.</summary>
internal sealed class QuietServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private volatile WebSocket? _socket;
    private int _sent;
    private int _answered;

    public QuietServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Run(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            _socket = socket;
            await ServeAsync(socket);
        });
    }

    public string Url => _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()
        .Replace("http://", "ws://", StringComparison.Ordinal) + "/sim";

    public Task StartAsync(CancellationToken ct) => _app.StartAsync(ct);

    public async Task PingAsync(CancellationToken ct)
    {
        await SendAsync(_socket!, """{"t":"ping"}""", ct);
        Interlocked.Increment(ref _sent);
    }

    /// <summary>Waits until the connector has answered every ping, so nothing is on its way any more.</summary>
    public Task SettledAsync(CancellationToken ct) =>
        Eventually.UntilAsync(() => Volatile.Read(ref _answered) == Volatile.Read(ref _sent), because: "every ping is answered", ct: ct);

    private async Task ServeAsync(WebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, _stop.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _stop.Token);
                    return;
                }

                using var message = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                switch (message.RootElement.GetProperty("t").GetString())
                {
                    case "hello":
                        await SendAsync(socket, """{"t":"welcome"}""", _stop.Token);
                        break;
                    case "inventory":
                        await SendAsync(socket, """{"t":"inventory","servers":[],"devices":[]}""", _stop.Token);
                        break;
                    case "catchUp":
                        await SendAsync(socket, """{"t":"catchUpDone"}""", _stop.Token);
                        break;
                    case "pong":
                        Interlocked.Increment(ref _answered);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // The test ends.
        }
    }

    private async Task SendAsync(WebSocket socket, string json, CancellationToken ct)
    {
        await _sending.WaitAsync(ct);
        try
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sending.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _app.DisposeAsync();
        _stop.Dispose();
        _sending.Dispose();
    }
}
