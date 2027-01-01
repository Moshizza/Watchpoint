using System.Net;
using System.Net.Sockets;

namespace Watchpoint.Integration.Sdk.Net;

/// <summary>The address a name leads to is one the node does not connect to for others (INT §10).</summary>
public sealed class AddressRefusedException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="AddressRefusedException"/> class.</summary>
    public AddressRefusedException()
        : base("The address is not one the node connects to.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AddressRefusedException"/> class.</summary>
    /// <param name="message">The message.</param>
    public AddressRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AddressRefusedException"/> class.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public AddressRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Which addresses a request that somebody else chose never goes to (INT §10), in every form an address can be written.</summary>
public static class OutboundAddresses
{
    /// <summary>The machine itself, its links, and what is not one machine.</summary>
    private static readonly IPNetwork[] _never =
    [
        .. new[]
        {
            "0.0.0.0/8", "127.0.0.0/8", "169.254.0.0/16", "224.0.0.0/4", "240.0.0.0/4",
            "::/127", "fe80::/10", "ff00::/8", "fd00:ec2::254/128", "2001::/32", "64:ff9b:1::/48",
        }.Select(IPNetwork.Parse),
    ];

    private static readonly IPNetwork _nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork _sixToFour = IPNetwork.Parse("2002::/16");
    private static readonly IPNetwork _compatible = IPNetwork.Parse("::/96");

    /// <summary>Whether a request may go to an address.</summary>
    /// <param name="address">The address.</param>
    /// <param name="refused">What is refused besides; asked for the address and for the IPv4 address in it.</param>
    /// <returns><see langword="true"/> when it may.</returns>
    public static bool IsAllowed(IPAddress address, Func<IPAddress, bool>? refused = null)
    {
        ArgumentNullException.ThrowIfNull(address);

        // Without its zone: fe80::1%2 is the same address.
        var plain = address.AddressFamily == AddressFamily.InterNetworkV6 ? new IPAddress(address.GetAddressBytes()) : address;
        return IsAllowedAsWritten(plain, refused) && (InnerOf(plain) is not { } inner || IsAllowedAsWritten(inner, refused));
    }

    /// <summary>Connects to a name when every address it has is allowed: the address that was checked is the one that is used.</summary>
    /// <param name="endpoint">The name and the port.</param>
    /// <param name="refused">What is refused besides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The connection.</returns>
    /// <exception cref="AddressRefusedException">One of its addresses is not allowed.</exception>
    internal static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, Func<IPEndPoint, bool> refused, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0 || !addresses.All(a => IsAllowed(a, x => refused(new IPEndPoint(x, endpoint.Port)))))
        {
            throw new AddressRefusedException();
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsAllowedAsWritten(IPAddress address, Func<IPAddress, bool>? refused) => !_never.Any(n => n.Contains(address)) && refused?.Invoke(address) != true;

    /// <summary>The IPv4 address that an IPv6 address stands for: mapped, compatible, translated (NAT64) or tunnelled (6to4).</summary>
    private static IPAddress? InnerOf(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return null;
        }

        var bytes = address.GetAddressBytes();
        return address.IsIPv4MappedToIPv6 || _nat64.Contains(address) || _compatible.Contains(address) ? new IPAddress(bytes.AsSpan(12, 4))
            : _sixToFour.Contains(address) ? new IPAddress(bytes.AsSpan(2, 4))
            : null;
    }
}
