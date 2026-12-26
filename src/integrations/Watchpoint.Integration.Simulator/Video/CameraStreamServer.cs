using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Simulator.Engine.Video;

namespace Watchpoint.Integration.Simulator.Video;

/// <summary>
/// Serves the pictures of the simulated cameras as H.264 over HTTP, on loopback only and with a password that is new at every start (C-SIM §6.7).
/// It listens from the first stream on.
/// </summary>
internal sealed class CameraStreamServer(TimeProvider time) : IAsyncDisposable
{
    internal const int PicturesPerSecond = 5;
    private const int MaxStreams = 64;
    private const int MaxRequest = 8 * 1024;
    private static readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _lock = new();
    private readonly List<Task> _tasks = [];
    private readonly StreamCredentials _credentials = new("viewer", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
    private readonly Dictionary<string, Func<int, StreamPicture>> _streams = new(StringComparer.Ordinal);
    private TcpListener? _listener;
    private int _open;

    /// <summary>What a stream shows at a time.</summary>
    /// <param name="Name">The name of the camera.</param>
    /// <param name="View">Where it looks.</param>
    /// <param name="At">The time in the picture.</param>
    internal readonly record struct StreamPicture(string Name, CameraView View, DateTimeOffset At);

    /// <summary>Gets the number of open streams.</summary>
    internal int OpenStreams => Volatile.Read(ref _open);

    /// <summary>Makes a stream and says where it is. The same path is the same stream.</summary>
    /// <param name="path">The path, e.g. <c>/live/cam-0001/main</c>.</param>
    /// <param name="picture">Gives the picture with a number, counted from the start of the viewer.</param>
    /// <returns>The source.</returns>
    public StreamSource Add(string path, Func<int, StreamPicture> picture)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
            if (_listener is null)
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _tasks.Add(AcceptAsync(_listener));
            }

            _streams[path] = picture;
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            return new StreamSource(new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}{path}")), _credentials, null, "h264", false);
        }
    }

    /// <summary>Forgets a stream; who watches it goes on until they leave.</summary>
    /// <param name="path">The path.</param>
    public void Remove(string path)
    {
        lock (_lock)
        {
            _streams.Remove(path);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] tasks;
        lock (_lock)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            _stopping.Cancel();
            _listener?.Dispose();
            tasks = [.. _tasks];
        }

        await Task.WhenAll(tasks);
        _stopping.Dispose();
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stopping.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                if (_stopping.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            lock (_lock)
            {
                _tasks.RemoveAll(t => t.IsCompleted);
                _tasks.Add(ServeAsync(client));
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var open = Interlocked.Increment(ref _open);
            try
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();
                var (status, picture, small) = await ReadRequestAsync(stream, _stopping.Token);
                if (open > MaxStreams && picture is not null)
                {
                    (status, picture) = ("503 Service Unavailable", null);
                }

                var head = $"HTTP/1.1 {status}\r\n{(status.StartsWith("401", StringComparison.Ordinal) ? "WWW-Authenticate: Basic realm=\"camera\"\r\n" : string.Empty)}Content-Type: video/h264\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stopping.Token);
                if (picture is not null)
                {
                    await PlayAsync(stream, picture, small, _stopping.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The viewer left, or the connection ends.
            }
            finally
            {
                Interlocked.Decrement(ref _open);
            }
        }
    }

    private async Task PlayAsync(NetworkStream stream, Func<int, StreamPicture> picture, bool small, CancellationToken ct)
    {
        var frame = small ? new VideoFrame(10, 6) : new VideoFrame(20, 12);
        var encoder = new RawH264Encoder(frame.BlocksWide, frame.BlocksHigh);
        using var clock = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / PicturesPerSecond), time);
        for (var number = 0; ; number++)
        {
            var next = picture(number);
            TestScene.Draw(frame, next.Name, next.View, next.At);
            await stream.WriteAsync(encoder.Encode(frame, number % (2 * PicturesPerSecond) == 0), ct);
            await clock.WaitForNextTickAsync(ct);
        }
    }

    /// <summary>Reads the head of a request: <c>GET</c>, one of the streams, and the password.</summary>
    private async Task<(string Status, Func<int, StreamPicture>? Picture, bool Small)> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var late = new CancellationTokenSource(_requestTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, late.Token);
        var buffer = new byte[MaxRequest];
        var length = 0;
        while (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0)
        {
            var read = length < buffer.Length ? await stream.ReadAsync(buffer.AsMemory(length), linked.Token) : 0;
            if (read == 0)
            {
                return ("400 Bad Request", null, false);
            }

            length += read;
        }

        var lines = Encoding.ASCII.GetString(buffer, 0, length).Split("\r\n");
        var request = lines[0].Split(' ');
        var given = lines.Where(l => l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)).Select(l => l[(l.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim()).FirstOrDefault() ?? string.Empty;
        var wanted = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(_credentials.User + ":" + _credentials.Password));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(wanted)))
        {
            return ("401 Unauthorized", null, false);
        }

        if (request is not ["GET", var path, _])
        {
            return ("405 Method Not Allowed", null, false);
        }

        lock (_lock)
        {
            return _streams.TryGetValue(path, out var picture) ? ("200 OK", picture, path.EndsWith("/sub", StringComparison.Ordinal)) : ("404 Not Found", null, false);
        }
    }
}
