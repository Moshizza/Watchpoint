using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Watchpoint.Api.Internal.Discovery;

/// <summary>The multicast DNS socket of the advertiser (faked in tests).</summary>
internal interface IMulticastSocket : IDisposable
{
    /// <summary>Sends a datagram to the mDNS group, or to <paramref name="unicastTo"/> (legacy unicast answers).</summary>
    /// <param name="datagram">The message.</param>
    /// <param name="unicastTo">The querier, or <see langword="null"/> for the group.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    ValueTask SendAsync(byte[] datagram, IPEndPoint? unicastTo, CancellationToken ct);

    /// <summary>Receives the next datagram.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The datagram and its sender.</returns>
    ValueTask<(byte[] Datagram, IPEndPoint From)> ReceiveAsync(CancellationToken ct);
}

/// <summary>IPv4 multicast DNS on <c>224.0.0.251:5353</c>, joined on every up IPv4 interface (RFC 6762).</summary>
internal sealed class UdpMulticastSocket : IMulticastSocket
{
    /// <summary>The mDNS port.</summary>
    public const int Port = 5353;

    private static readonly IPAddress _group = IPAddress.Parse("224.0.0.251");
    private static readonly IPEndPoint _groupEndPoint = new(_group, Port);
    private readonly Socket _socket;

    public UdpMulticastSocket()
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            // Other responders (Bonjour, Avahi) share the port.
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _socket.Bind(new IPEndPoint(IPAddress.Any, Port));
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
            var joined = 0;
            foreach (var address in InterfaceAddresses())
            {
                try
                {
                    _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(_group, address));
                    joined++;
                }
                catch (SocketException)
                {
                    // An interface without multicast: the others still answer.
                }
            }

            if (joined == 0)
            {
                _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(_group, IPAddress.Any));
            }
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    /// <summary>The unicast addresses of the up, non-loopback interfaces.</summary>
    /// <returns>IPv4 and IPv6 (not link-local IPv6) addresses.</returns>
    public static IReadOnlyList<IPAddress> UnicastAddresses() =>
        [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork
                || (a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal))
            .Distinct()];

    public async ValueTask SendAsync(byte[] datagram, IPEndPoint? unicastTo, CancellationToken ct) =>
        await _socket.SendToAsync(datagram, SocketFlags.None, unicastTo ?? _groupEndPoint, ct).ConfigureAwait(false);

    public async ValueTask<(byte[] Datagram, IPEndPoint From)> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[9000];
        var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
        return (buffer[..result.ReceivedBytes], (IPEndPoint)result.RemoteEndPoint);
    }

    public void Dispose() => _socket.Dispose();

    private static IEnumerable<IPAddress> InterfaceAddresses() =>
        UnicastAddresses().Where(a => a.AddressFamily == AddressFamily.InterNetwork);
}
