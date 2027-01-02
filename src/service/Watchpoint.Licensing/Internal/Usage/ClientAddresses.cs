using System.Net;
using System.Net.Sockets;
using Watchpoint.Identity.Contracts;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>Finds a desktop or web client that is in use from two addresses at the same time (spec LIC §7). It is told, and nothing else.</summary>
internal sealed class ClientAddresses(ISessionRegistry sessions, TimeProvider time)
{
    /// <summary>A client in use renews its session more often than this.</summary>
    public static readonly TimeSpan InUse = TimeSpan.FromMinutes(20);

    /// <summary>How long both must be in use: a computer that changes its network leaves a session behind.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(45);

    private Dictionary<string, DateTimeOffset> _since = new(StringComparer.Ordinal);

    /// <summary>Looks at the sessions of now.</summary>
    /// <returns>Whether a client has been at two addresses for long enough.</returns>
    public bool Look()
    {
        var now = time.GetUtcNow();
        var two = sessions.ListActive(new SessionQuery())
            .Where(s => s.ClientKind is ClientKind.Desktop or ClientKind.Web && now - s.LastActivityAt < InUse)
            .GroupBy(s => $"{s.ClientKind} {s.ClientInstanceId}", StringComparer.Ordinal)
            .Where(g => g.Select(s => Place(s.RemoteIp)).OfType<(AddressFamily Family, string Network)>().Distinct().GroupBy(p => p.Family).Any(f => f.Count() > 1))
            .Select(g => g.Key);
        _since = two.ToDictionary(client => client, client => _since.GetValueOrDefault(client, now), StringComparer.Ordinal);
        return _since.Values.Any(since => now - since >= Settle);
    }

    // One computer can come by IPv4 and by IPv6, and has several addresses in its IPv6 network.
    private static (AddressFamily Family, string Network)? Place(string? address)
    {
        if (!IPAddress.TryParse(address, out var ip))
        {
            return null;
        }

        ip = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        return (ip.AddressFamily, Convert.ToHexString(ip.GetAddressBytes().AsSpan(0, ip.AddressFamily == AddressFamily.InterNetwork ? 4 : 8)));
    }
}
