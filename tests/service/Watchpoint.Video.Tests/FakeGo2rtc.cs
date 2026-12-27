using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Shouldly;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Proxy;

namespace Watchpoint.Video.Tests;

/// <summary>A stand-in for go2rtc and its process: what it was told, and answers like those of the real one (ADR-004).</summary>
internal sealed class FakeGo2rtc : IGatewayClient, IGatewayProcess, IGatewayFiles, IDisposable
{
    private readonly List<WebSocket> _sockets = [];

    public ConcurrentDictionary<string, string> Streams { get; } = new();

    /// <summary>Gets what was done with streams, in order.</summary>
    public List<string> Calls { get; } = [];

    public List<FakeSignalling> Signallings { get; } = [];

    public HashSet<string> Consumers { get; } = [];

    public string? Version { get; set; } = "1.11.0";

    public bool Installed { get; set; } = true;

    public bool HasDecoder { get; set; } = true;

    /// <summary>Gets or sets what a picture of a stream is, by the name of the stream.</summary>
    public Func<string, CancellationToken, Task<Result<byte[]>>> Frame { get; set; } = (_, _) => Task.FromResult<Result<byte[]>>((byte[])[0xFF, 0xD8, 0xFF, 7]);

    public string Program => "/opt/watchpoint/go2rtc";

    /// <summary>Gets or sets how often the program cannot be started.</summary>
    public int FailedStarts { get; set; }

    public int Starts { get; private set; }

    public int Restarts { get; private set; }

    /// <summary>Gets or sets what go2rtc answers to an offer: an error, or nothing at all.</summary>
    public string? OfferError { get; set; }

    public bool IgnoresOffers { get; set; }

    public bool RefusesSignalling { get; set; }

    /// <summary>Gets or sets a value indicating whether the first message to go2rtc is written at once, but its sending ends only with its cancellation.</summary>
    public bool SendsSlowly { get; set; }

    public event Action? Ended;

    public GatewayProgram Prepare() => new(Program, [], "/", line => line);

    public Task StartAsync(GatewayProgram program, CancellationToken ct)
    {
        if (FailedStarts > 0)
        {
            FailedStarts--;
            throw new IOException("no such program");
        }

        Starts++;
        return Task.CompletedTask;
    }

    public Task RestartAsync(CancellationToken ct)
    {
        Restarts++;
        Crash();
        return Task.CompletedTask;
    }

    /// <summary>The program ends and is started again: it has forgotten everything.</summary>
    public void Crash()
    {
        Streams.Clear();
        Consumers.Clear();
        Ended?.Invoke();
    }

    public Task<string?> VersionAsync(CancellationToken ct) => Task.FromResult(Version);

    public Task<Result> PutStreamAsync(string name, string source, CancellationToken ct)
    {
        if (Version is null)
        {
            return Task.FromResult<Result>(VideoErrors.GatewayUnavailableError());
        }

        Streams[name] = source;
        Calls.Add("put");
        return Task.FromResult(Result.Success());
    }

    public Task<Result> DeleteStreamAsync(string name, CancellationToken ct)
    {
        Streams.TryRemove(name, out _);
        Calls.Add("delete");
        return Task.FromResult(Result.Success());
    }

    public Task<Result<byte[]>> FrameAsync(string name, int maxBytes, CancellationToken ct)
    {
        Streams.ShouldContainKey(name);
        return Frame(name, ct);
    }

    public Task<IReadOnlyList<string>?> ConsumersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>?>(Version is null ? null : [.. Consumers]);

    public async Task<WebSocket> OpenAsync(string name, string userAgent, CancellationToken ct)
    {
        if (RefusesSignalling)
        {
            throw new WebSocketException("refused");
        }

        var (near, far) = await SocketPair.CreateAsync();
        _sockets.Add(far);
        var signalling = new FakeSignalling(this, name, userAgent, far);
        Signallings.Add(signalling);
        return SendsSlowly ? new SlowSocket(near) : near;
    }

    public void Dispose()
    {
        foreach (var socket in _sockets)
        {
            socket.Dispose();
        }
    }
}

/// <summary>One connection for signalling, on the side of go2rtc.</summary>
internal sealed class FakeSignalling
{
    private readonly FakeGo2rtc _gateway;
    private readonly WebSocket _socket;

    public FakeSignalling(FakeGo2rtc gateway, string stream, string agent, WebSocket socket)
    {
        (_gateway, Stream, Agent, _socket) = (gateway, stream, agent, socket);
        Done = Task.Run(RunAsync);
    }

    public string Stream { get; }

    public string Agent { get; }

    public List<SignalMessage> Received { get; } = [];

    /// <summary>Gets the end of the connection.</summary>
    public Task Done { get; }

    public Task SendAsync(string type, string value) => _socket.SendAsync(new SignalMessage(type, value).ToBytes(), WebSocketMessageType.Text, true, CancellationToken.None);

    public Task SendAsync(byte[] media) => _socket.SendAsync(media, WebSocketMessageType.Binary, true, CancellationToken.None);

    public void Cut() => _socket.Abort();

    private async Task RunAsync()
    {
        while (await SocketPair.ReadAsync(_socket) is { } text)
        {
            var message = SignalMessage.Read(text)!;
            lock (Received)
            {
                Received.Add(message);
            }

            if (message.Type != SignalMessage.Offer || _gateway.IgnoresOffers)
            {
                continue;
            }

            if (_gateway.OfferError is { } error)
            {
                await SendAsync(SignalMessage.Error, "webrtc/offer: " + error);
            }
            else
            {
                await SendAsync(SignalMessage.Answer, "answer");
            }
        }
    }
}

/// <summary>As a WebSocket whose sending is cancelled when the message is already on its way: it is cut, whoever cancelled.</summary>
/// <param name="inner">The connection.</param>
/// <param name="taken">When the other side has taken the first message; never without one.</param>
internal sealed class SlowSocket(WebSocket inner, Task? taken = null) : WebSocket
{
    private int _sent;

    public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;

    public override string? CloseStatusDescription => inner.CloseStatusDescription;

    public override WebSocketState State => inner.State;

    public override string? SubProtocol => inner.SubProtocol;

    public override void Abort() => inner.Abort();

    public override void Dispose() => inner.Dispose();

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => inner.ReceiveAsync(buffer, cancellationToken);

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        await inner.SendAsync(buffer, messageType, endOfMessage, CancellationToken.None);
        if (Interlocked.Increment(ref _sent) > 1)
        {
            return;
        }

        try
        {
            await (taken ?? Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken)).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            inner.Abort();
            throw;
        }
    }
}

/// <summary>Two ends of a WebSocket.</summary>
internal static class SocketPair
{
    public static async Task<(WebSocket Client, WebSocket Server)> CreateAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var near = new TcpClient { NoDelay = true };
        var connected = near.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        var far = await listener.AcceptTcpClientAsync();
        far.NoDelay = true;
        await connected;
        return (WebSocket.CreateFromStream(near.GetStream(), new WebSocketCreationOptions()), WebSocket.CreateFromStream(far.GetStream(), new WebSocketCreationOptions { IsServer = true }));
    }

    /// <summary>The next message, or <see langword="null"/> at the end of the connection.</summary>
    public static async Task<byte[]?> ReadAsync(WebSocket socket)
    {
        var buffer = new byte[256 * 1024];
        var length = 0;
        try
        {
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(length), CancellationToken.None);
                length += part.Count;
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return null;
                }

                if (part.EndOfMessage)
                {
                    return buffer[..length];
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            return null;
        }
    }
}
