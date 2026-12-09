using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Context;

namespace Watchpoint.Integrations.Loading;

/// <summary>
/// The inbound UDP sockets of a process (the node, or an isolated host: spec IRT §8, C-SNMP §6.3, IHO §5.3): one socket per (bind address, port). Registrations with the same
/// share key fan the socket's datagrams out to every handler; a registration without a share key owns its socket alone. Each
/// handler has its own bounded queue, so a slow connection never delays another; a full queue drops the datagram (logged).
/// </summary>
public sealed partial class UdpDispatcher(ILogger logger)
{
    /// <summary>The datagrams a handler may be behind before new ones are dropped.</summary>
    public const int QueueCapacity = 1024;

    private const int MaxDatagram = 65_535;

    private readonly Lock _lock = new();
    private readonly Dictionary<(IPAddress Bind, int Port), SharedSocket> _sockets = [];

    /// <summary>Gets the number of open sockets.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _sockets.Count;
            }
        }
    }

    /// <summary>Registers a handler; the socket is opened by the first registration and closed with the last.</summary>
    /// <exception cref="SocketException">The port cannot be bound (in use by another program, or not permitted).</exception>
    /// <exception cref="InvalidOperationException">The port is already registered without the same share key.</exception>
    public InboundRegistration Register(Guid connection, int port, IPAddress bindAddress, string? shareKey, Func<UdpDatagram, CancellationToken, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        ArgumentNullException.ThrowIfNull(handler);
        SharedSocket socket;
        Subscriber subscriber;
        lock (_lock)
        {
            var key = (bindAddress, port);
            if (port == 0 || !_sockets.TryGetValue(key, out socket!))
            {
                socket = new SharedSocket(bindAddress, port, shareKey, logger);
                key = (bindAddress, socket.LocalEndPoint.Port);
                _sockets[key] = socket;
            }
            else if (shareKey is null || socket.ShareKey != shareKey)
            {
                throw new InvalidOperationException($"UDP {bindAddress}:{port} is already registered by another connector.");
            }

            subscriber = socket.Add(connection, handler);
        }

        return new InboundRegistration(socket.LocalEndPoint.ToString(), async () =>
        {
            bool last;
            lock (_lock)
            {
                last = socket.Remove(subscriber);
                if (last)
                {
                    _sockets.Remove((bindAddress, socket.LocalEndPoint.Port));
                }
            }

            await subscriber.DisposeAsync().ConfigureAwait(false);
            if (last)
            {
                await socket.DisposeAsync().ConfigureAwait(false);
            }
        });
    }

    /// <summary>One bound socket and its handlers.</summary>
    private sealed class SharedSocket : IAsyncDisposable
    {
        private readonly Socket _socket;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private volatile Subscriber[] _subscribers = [];

        public SharedSocket(IPAddress bindAddress, int port, string? shareKey, ILogger logger)
        {
            ShareKey = shareKey;
            _logger = logger;
            _socket = new Socket(bindAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    // Do not end the receive loop when an ICMP port-unreachable follows a reply.
                    _socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
                }

                _socket.Bind(new IPEndPoint(bindAddress, port));
            }
            catch
            {
                _socket.Dispose();
                throw;
            }

            LocalEndPoint = (IPEndPoint)_socket.LocalEndPoint!;
            _loop = Task.Run(() => ReceiveAsync(_cts.Token), CancellationToken.None);
        }

        public string? ShareKey { get; }

        public IPEndPoint LocalEndPoint { get; }

        public Subscriber Add(Guid connection, Func<UdpDatagram, CancellationToken, ValueTask> handler)
        {
            var subscriber = new Subscriber(connection, handler, LocalEndPoint.ToString(), _logger);
            _subscribers = [.. _subscribers, subscriber];
            return subscriber;
        }

        /// <summary>Removes a handler; returns whether it was the last one.</summary>
        public bool Remove(Subscriber subscriber)
        {
            _subscribers = [.. _subscribers.Where(s => s != subscriber)];
            return _subscribers.Length == 0;
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _socket.Dispose();
            await _loop.ConfigureAwait(false);
            _cts.Dispose();
        }

        private async Task ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[MaxDatagram];
            EndPoint any = new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    // A transient error (e.g. connection reset reported for an earlier reply): keep receiving.
                    continue;
                }

                var remote = (IPEndPoint)received.RemoteEndPoint;
                var datagram = new UdpDatagram(buffer.AsSpan(0, received.ReceivedBytes).ToArray(), remote)
                {
                    Reply = async (data, token) => await _socket.SendToAsync(data, SocketFlags.None, remote, token).ConfigureAwait(false),
                };
                foreach (var subscriber in _subscribers)
                {
                    subscriber.Post(datagram);
                }
            }
        }
    }

    /// <summary>One handler with its queue and consumer.</summary>
    private sealed class Subscriber : IAsyncDisposable
    {
        private readonly Channel<UdpDatagram> _queue = Channel.CreateBounded<UdpDatagram>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        private readonly Guid _connection;
        private readonly Func<UdpDatagram, CancellationToken, ValueTask> _handler;
        private readonly string _endpoint;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _consumer;

        public Subscriber(Guid connection, Func<UdpDatagram, CancellationToken, ValueTask> handler, string endpoint, ILogger logger)
        {
            _connection = connection;
            _handler = handler;
            _endpoint = endpoint;
            _logger = logger;
            _consumer = Task.Run(() => ConsumeAsync(_cts.Token), CancellationToken.None);
        }

        public void Post(UdpDatagram datagram)
        {
            if (!_queue.Writer.TryWrite(datagram))
            {
                DatagramDropped(_logger, _connection, _endpoint, _queue.Reader.Count);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _queue.Writer.TryComplete();
            await _cts.CancelAsync().ConfigureAwait(false);
            await _consumer.ConfigureAwait(false);
            _cts.Dispose();
        }

        private async Task ConsumeAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var datagram in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        await _handler(datagram, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        HandlerFailed(_logger, ex, _connection, "udp");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Unregistered.
            }
        }
    }

    [LoggerMessage(EventId = 1847, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: the inbound handler for {Path} failed")]
    private static partial void HandlerFailed(ILogger logger, Exception exception, Guid connectionId, string path);

    [LoggerMessage(EventId = 1848, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: UDP datagram on {Endpoint} dropped, the handler is {Backlog} datagrams behind")]
    private static partial void DatagramDropped(ILogger logger, Guid connectionId, string endpoint, int backlog);
}
