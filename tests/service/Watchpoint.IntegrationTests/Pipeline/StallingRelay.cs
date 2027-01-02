using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Watchpoint.IntegrationTests.Pipeline;

/// <summary>A TCP relay in front of a NATS server that can hold back what the server sends, like a network that stalls for a moment.</summary>
internal sealed class StallingRelay : IAsyncDisposable
{
    private readonly Uri _server;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _tasks = [];
    private volatile TaskCompletionSource _open = Opened();
    private volatile Tuple<string, TaskCompletionSource>? _stallOn;
    private int _unsubscribed;
    private int _asked;
    private long _askedAt = Stopwatch.GetTimestamp();

    public StallingRelay(string serverUrl)
    {
        _server = new Uri(serverUrl);
        _listener.Start();
        _tasks.Add(AcceptAsync());
    }

    public string Url => $"nats://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    /// <summary>Gets how many subscriptions the clients have ended: a pull request that is given up ends its own.</summary>
    public int Unsubscribed => Volatile.Read(ref _unsubscribed);

    /// <summary>Gets how often clients asked for messages, at least: requests sent together count once.</summary>
    public int Asked => Volatile.Read(ref _asked);

    /// <summary>Gets how long ago a client asked for messages the last time.</summary>
    public TimeSpan SinceAsked => Stopwatch.GetElapsedTime(Interlocked.Read(ref _askedAt));

    /// <summary>Holds back everything the server sends until <see cref="Resume"/>.</summary>
    public void Stall() => _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Resume() => _open.TrySetResult();

    /// <summary>Holds back what the server sends from the moment a client asks for something with this text.</summary>
    /// <param name="request">A part of the subject of the request.</param>
    /// <returns>Completes when a client has asked.</returns>
    public Task StallOnAsync(string request)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stallOn = Tuple.Create(request, asked);
        return asked.Task;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        Resume();
        _listener.Stop();
        await Task.WhenAll(_tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    private static TaskCompletionSource Opened()
    {
        var open = new TaskCompletionSource();
        open.SetResult();
        return open;
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            _tasks.Add(RelayAsync(client));
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using var near = client;
        using var far = new TcpClient { NoDelay = true };
        near.NoDelay = true;
        await far.ConnectAsync(_server.Host, _server.Port, _stop.Token);
        await Task.WhenAny(
            CopyAsync(near.GetStream(), far.GetStream(), count: true),
            CopyAsync(far.GetStream(), near.GetStream(), count: false));
    }

    private async Task CopyAsync(NetworkStream from, NetworkStream to, bool count)
    {
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await from.ReadAsync(buffer, _stop.Token)) > 0)
        {
            if (count)
            {
                var sent = Encoding.ASCII.GetString(buffer, 0, read);
                Interlocked.Add(ref _unsubscribed, sent.Split("UNSUB ").Length - 1);
                if (_stallOn is { } stall && sent.Contains(stall.Item1, StringComparison.Ordinal))
                {
                    // Before the server has it, so before it can answer.
                    _stallOn = null;
                    Stall();
                    stall.Item2.TrySetResult();
                }

                if (sent.Contains("$JS.API.CONSUMER.MSG.NEXT.", StringComparison.Ordinal))
                {
                    Interlocked.Exchange(ref _askedAt, Stopwatch.GetTimestamp());
                    Interlocked.Increment(ref _asked);
                }
            }
            else
            {
                await _open.Task;
            }

            await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
        }
    }
}
