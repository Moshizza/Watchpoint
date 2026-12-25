using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Watchpoint.Pipeline.Tests;

/// <summary>
/// Just enough of a NATS server for a client to connect; after <see cref="StopReading"/> it reads nothing more, as a
/// server that cannot keep up, so the client's writes block.
/// </summary>
internal sealed class StalledNatsServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _accepting;
    private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> _clients = [];
    private volatile bool _stalled;

    public StalledNatsServer()
    {
        // Inherited by the accepted sockets: little is buffered on the way, so a write blocks soon.
        _listener.Server.ReceiveBufferSize = 4096;
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public string Url => $"nats://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public void StopReading() => _stalled = true;

    /// <summary>Reads what is left and completes when every client has closed its connection.</summary>
    public Task DrainToCloseAsync()
    {
        _resumed.TrySetResult();
        lock (_clients)
        {
            return Task.WhenAll(_clients);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = ServeAsync(await _listener.AcceptTcpClientAsync(_stopping.Token));
                lock (_clients)
                {
                    _clients.Add(client);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        await DrainToCloseAsync();
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                await stream.WriteAsync("INFO {\"server_id\":\"stalled\",\"version\":\"2.11.0\",\"proto\":1,\"max_payload\":8388608,\"headers\":true}\r\n"u8.ToArray(), _stopping.Token);
                var buffer = new byte[4096];
                var received = "";
                while (true)
                {
                    if (_stalled)
                    {
                        await _resumed.Task.WaitAsync(_stopping.Token);
                    }

                    var read = await stream.ReadAsync(buffer, _stopping.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    received += Encoding.ASCII.GetString(buffer, 0, read);
                    if (_resumed.Task.IsCompleted)
                    {
                        received = "";
                    }
                    else
                    {
                        // One PONG for every PING: the client waits for each, and two can arrive in one read.
                        int ping;
                        while ((ping = received.IndexOf("PING\r\n", StringComparison.Ordinal)) >= 0)
                        {
                            await stream.WriteAsync("PONG\r\n"u8.ToArray(), _stopping.Token);
                            received = received[(ping + "PING\r\n".Length)..];
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
                // The client dropped the connection.
            }
        }
    }
}
