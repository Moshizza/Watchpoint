using System.Net;
using System.Net.Sockets;

namespace Watchpoint.Testing.Net;

/// <summary>
/// Free loopback ports for servers whose port must be known before they start (spec TST §4). A server that can bind port 0 and
/// tell its port afterwards does not need this.
/// </summary>
public static class TestPorts
{
    /// <summary>The lowest port handed out.</summary>
    public const int First = 20_000;

    /// <summary>
    /// The highest port handed out. Linux takes the ports of outgoing connections from 32768 up (Windows and macOS from 49152): a port
    /// from that range is free when it is looked up and can belong to any connection a moment later, before the server binds it.
    /// </summary>
    public const int Last = 32_767;

    private const int Count = Last - First + 1;

    private static readonly Lock _lock = new();

    // Test programs that run side by side start at different places.
    private static int _next = (int)((uint)Environment.ProcessId * 257u % Count);
    private static int _left = Count;

    /// <summary>A port free for TCP and UDP on the loopback address, never handed out twice by this process.</summary>
    /// <returns>The port.</returns>
    /// <exception cref="InvalidOperationException">Every port was handed out or is in use.</exception>
    public static int Free()
    {
        lock (_lock)
        {
            while (_left-- > 0)
            {
                var port = First + _next;
                _next = (_next + 1) % Count;
                if (IsFree(port))
                {
                    return port;
                }
            }

            throw new InvalidOperationException($"No free port left from {First} to {Last}.");
        }
    }

    private static bool IsFree(int port)
    {
        try
        {
            using var tcp = new TcpListener(IPAddress.Loopback, port);
            tcp.Start();
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
