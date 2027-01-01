using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>
/// The product itself, where scripts never send a request to (SCR §9): every port of this machine and of the other nodes, and the ports of the
/// database, event log and telemetry servers. Names are looked up again after a while; one that cannot be looked up keeps the addresses it had.
/// </summary>
internal sealed class ScriptHttpTargets(
    IConfiguration configuration, NodeSettings node, TimeProvider time, IClusterMembership? membership = null, Func<string, CancellationToken, Task<IPAddress[]>>? lookUp = null) : IScriptHttpTargets
{
    private const int PostgresPort = 5432;
    private const int NatsPort = 4222;

    private static readonly TimeSpan _fresh = TimeSpan.FromSeconds(30);

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _lookUp = lookUp ?? ((name, ct) => Dns.GetHostAddressesAsync(name, ct));
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long At, IPAddress[] Addresses)> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<Func<IPEndPoint, bool>> RefusedAsync(CancellationToken ct)
    {
        var machines = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => Plain(a.Address)).ToHashSet();
        foreach (var addresses in await Task.WhenAll(Machines().Distinct(StringComparer.OrdinalIgnoreCase).Select(n => AddressesAsync(n, ct))).ConfigureAwait(false))
        {
            machines.UnionWith(addresses);
        }

        HashSet<IPEndPoint> servers = [];
        foreach (var addresses in await Task.WhenAll(Servers().Distinct().Select(async s => (await AddressesAsync(s.Host, ct).ConfigureAwait(false)).Select(a => new IPEndPoint(a, s.Port)))).ConfigureAwait(false))
        {
            servers.UnionWith(addresses);
        }

        return e => machines.Contains(Plain(e.Address)) || servers.Contains(new IPEndPoint(Plain(e.Address), e.Port));
    }

    /// <summary>The names and addresses of the nodes: a node may listen on every address, then its name is what is known.</summary>
    private IEnumerable<string> Machines() =>
        (membership?.Members ?? []).SelectMany(m => m.Endpoints.Where(e => e.Scheme != "nats").Select(e => e.DnsSafeHost).Append(m.Name))
            .Concat(node.Nats.Routes.Select(HostOf).OfType<string>()).Where(h => h.Length > 0 && h is not ("*" or "+" or "0.0.0.0" or "::"));

    private IEnumerable<(string Host, int Port)> Servers()
    {
        foreach (var database in configuration.GetSection("Database:Databases").GetChildren())
        {
            var port = database.GetValue("Port", PostgresPort);
            foreach (var host in (database["Host"] ?? string.Empty).Split(',').Concat(database.GetSection("AdditionalHosts").GetChildren().Select(h => h.Value ?? string.Empty)))
            {
                var parts = host.Trim();
                var own = parts.LastIndexOf(':');
                var hasPort = own > 0 && parts.IndexOf(':', StringComparison.Ordinal) == own && int.TryParse(parts[(own + 1)..], out _);
                if (parts.Length > 0 && parts[0] != '/')
                {
                    yield return hasPort ? (parts[..own], int.Parse(parts[(own + 1)..], System.Globalization.CultureInfo.InvariantCulture)) : (parts, port);
                }
            }
        }

        foreach (var address in new[] { node.Nats.Url, node.Telemetry.Otlp.Endpoint }.Concat((membership?.Members ?? []).SelectMany(m => m.Endpoints).Where(e => e.Scheme == "nats").Select(e => e.ToString())))
        {
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
            {
                yield return (uri.DnsSafeHost, uri.Port > 0 ? uri.Port : NatsPort);
            }
        }
    }

    private async Task<IPAddress[]> AddressesAsync(string name, CancellationToken ct)
    {
        if (IPAddress.TryParse(name, out var address))
        {
            return [Plain(address)];
        }

        if (_names.TryGetValue(name, out var known) && time.GetElapsedTime(known.At) < _fresh)
        {
            return known.Addresses;
        }

        IPAddress[] found;
        try
        {
            found = [.. (await _lookUp(name, ct).ConfigureAwait(false)).Select(Plain)];
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            found = known.Addresses ?? [];
        }

        _names[name] = (time.GetTimestamp(), found);
        return found;
    }

    private static string? HostOf(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.DnsSafeHost : null;

    private static IPAddress Plain(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address.AddressFamily == AddressFamily.InterNetworkV6 ? new IPAddress(address.GetAddressBytes()) : address;
}
