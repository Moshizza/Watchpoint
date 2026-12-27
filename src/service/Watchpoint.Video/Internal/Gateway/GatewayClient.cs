using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Video.Internal.Gateway;

/// <summary>What the node asks of the gateway.</summary>
internal interface IGatewayClient
{
    /// <summary>The version of go2rtc; <see langword="null"/> when it does not answer.</summary>
    Task<string?> VersionAsync(CancellationToken ct);

    /// <summary>Adds a stream, or gives it another source.</summary>
    Task<Result> PutStreamAsync(string name, string source, CancellationToken ct);

    /// <summary>Forgets a stream. Who watches it goes on.</summary>
    Task<Result> DeleteStreamAsync(string name, CancellationToken ct);

    /// <summary>The next whole picture of a stream as a JPEG. It takes as long as <paramref name="ct"/> lets it.</summary>
    Task<Result<byte[]>> FrameAsync(string name, int maxBytes, CancellationToken ct);

    /// <summary>The user agents of everybody go2rtc sends something to; <see langword="null"/> when it does not answer.</summary>
    Task<IReadOnlyList<string>?> ConsumersAsync(CancellationToken ct);

    /// <summary>Opens the signalling of a stream, under a user agent of its own.</summary>
    Task<WebSocket> OpenAsync(string name, string userAgent, CancellationToken ct);
}

/// <summary>The interface of go2rtc over its Unix socket (spec VID §4). A source can hold a password: no error here repeats what go2rtc says.</summary>
internal sealed class GatewayClient : IGatewayClient, IDisposable
{
    private static readonly Uri _base = new("http://gateway/");
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);
    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _http;
    private readonly AuthenticationHeaderValue _credentials;
    private readonly TimeProvider _time;

    public GatewayClient(GatewayFiles files, TimeProvider time)
        : this(files.Socket, files.Password, time)
    {
    }

    internal GatewayClient(string socket, string password, TimeProvider time)
    {
        _time = time;
        _credentials = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(GatewayFiles.User + ":" + password)));
        _handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, ct) =>
            {
                var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await connection.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct).ConfigureAwait(false);
                    return new NetworkStream(connection, ownsSocket: true);
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
            },
        };
        _http = new HttpClient(_handler, disposeHandler: false) { BaseAddress = _base, Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Authorization = _credentials;
    }

    public async Task<string?> VersionAsync(CancellationToken ct)
    {
        using var answer = await JsonAsync("api", ct).ConfigureAwait(false);
        return answer?.RootElement.TryGetProperty("version", out var version) == true ? version.GetString() : null;
    }

    public Task<Result> PutStreamAsync(string name, string source, CancellationToken ct) =>

        // PATCH, not PUT: that one writes the source with its password into the configuration file.
        SendAsync(HttpMethod.Patch, $"api/streams?name={Uri.EscapeDataString(name)}&src={Uri.EscapeDataString(source)}", ct);

    public async Task<Result> DeleteStreamAsync(string name, CancellationToken ct)
    {
        // go2rtc forgets the stream first and then says that its configuration has no such entry: the status says nothing.
        var sent = await SendAsync(HttpMethod.Delete, $"api/streams?src={Uri.EscapeDataString(name)}", ct).ConfigureAwait(false);
        return sent.IsSuccess || sent.Error.Kind == ErrorKind.Unprocessable ? Result.Success() : sent;
    }

    public async Task<Result<byte[]>> FrameAsync(string name, int maxBytes, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(new Uri("api/frame.jpeg?src=" + Uri.EscapeDataString(name), UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return VideoProviderErrors.SourceFailedError();
            }

            await using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var image = new MemoryStream();
            var part = new byte[64 * 1024];
            while (await content.ReadAsync(part, ct).ConfigureAwait(false) is > 0 and var count)
            {
                if (image.Length + count > maxBytes)
                {
                    return VideoProviderErrors.PictureTooLargeError();
                }

                image.Write(part, 0, count);
            }

            return image.ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return VideoErrors.GatewayUnavailableError();
        }
    }

    public async Task<IReadOnlyList<string>?> ConsumersAsync(CancellationToken ct)
    {
        using var answer = await JsonAsync("api/streams", ct).ConfigureAwait(false);
        if (answer is null)
        {
            return null;
        }

        List<string> agents = [];
        foreach (var stream in answer.RootElement.EnumerateObject())
        {
            if (stream.Value.TryGetProperty("consumers", out var consumers) && consumers.ValueKind == JsonValueKind.Array)
            {
                agents.AddRange(consumers.EnumerateArray().Select(c => c.TryGetProperty("user_agent", out var agent) ? agent.GetString() ?? string.Empty : string.Empty));
            }
        }

        return agents;
    }

    public async Task<WebSocket> OpenAsync(string name, string userAgent, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Authorization", _credentials.ToString());
            socket.Options.SetRequestHeader("User-Agent", userAgent);
            using var invoker = new HttpMessageInvoker(_handler, disposeHandler: false);
            await socket.ConnectAsync(new Uri("ws://gateway/api/ws?src=" + Uri.EscapeDataString(name)), invoker, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
    }

    private async Task<Result> SendAsync(HttpMethod method, string path, CancellationToken ct)
    {
        using var late = new CancellationTokenSource(_timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, late.Token);
        try
        {
            using var request = new HttpRequestMessage(method, path);
            using var response = await _http.SendAsync(request, linked.Token).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK ? Result.Success() : Error.Unprocessable(VideoProviderErrors.SourceFailed);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return VideoErrors.GatewayUnavailableError();
        }
    }

    private async Task<JsonDocument?> JsonAsync(string path, CancellationToken ct)
    {
        using var late = new CancellationTokenSource(_timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, late.Token);
        try
        {
            await using var answer = await _http.GetStreamAsync(path, linked.Token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(answer, cancellationToken: linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }
}
