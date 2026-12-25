using Watchpoint.Cluster.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>
/// What the cluster asks about connections (CLU §9), from the integrations and the registry. They depend on the cluster's ownership, so they are looked up
/// when they are asked for: the cluster knows no connection before the connection manager declared it.
/// </summary>
/// <param name="services">The services.</param>
internal sealed class PlacementSource(IServiceProvider services) : IPlacementSource
{
    private readonly Lock _gate = new();
    private Dictionary<ConnectionId, int> _devices = [];
    private long _countedAt = -1;
    private volatile bool _asked;

    /// <inheritdoc />
    public IReadOnlyList<Guid> LinkedHosts =>
        _asked && services.GetService<IRemoteHosts>() is { } hosts ? [.. hosts.Hosts.Where(h => h.State == HostState.Ready).Select(h => h.Id).Order()] : [];

    /// <inheritdoc />
    public ConnectionPlacement? Find(ConnectionId connection)
    {
        _asked = true;
        if (services.GetService<IConnectionManager>()?.Get(connection).TryGetValue(out var found, out _) != true)
        {
            return null;
        }

        // The package runs where its host is, not on the node.
        if (found!.HostMode == HostMode.Remote)
        {
            return new ConnectionPlacement(Devices(connection), RemoteHost: found.HostId?.Value);
        }

        var platforms = services.GetService<IPackageCatalog>()?.Get(found.PackageId, found.PackageVersion) is { } package && package.TryGetValue(out var info, out _) && info.Platforms.Count > 0
            ? info.Platforms : null;
        return new ConnectionPlacement(Devices(connection), platforms);
    }

    /// <summary>The devices of a connection, counted once per revision of the registry.</summary>
    private int Devices(ConnectionId connection)
    {
        if (services.GetService<IRegistryReader>() is not { } registry)
        {
            return 0;
        }

        lock (_gate)
        {
            try
            {
                var revision = registry.Revision;
                if (revision != _countedAt)
                {
                    _devices = Count(registry);
                    _countedAt = revision;
                }
            }
            catch (InvalidOperationException)
            {
                // The registry is not loaded yet.
                return 0;
            }

            return _devices.GetValueOrDefault(connection);
        }
    }

    private static Dictionary<ConnectionId, int> Count(IRegistryReader registry)
    {
        var counts = new Dictionary<ConnectionId, int>();
        var connections = new Dictionary<ServerId, ConnectionId?>();
        string? cursor = null;
        do
        {
            var page = registry.QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var device in page.Items)
            {
                if (!connections.TryGetValue(device.ServerId, out var connection))
                {
                    connections[device.ServerId] = connection = registry.GetServer(device.ServerId).TryGetValue(out var server, out _) ? server.ConnectionId : null;
                }

                if (connection is { } id)
                {
                    counts[id] = counts.GetValueOrDefault(id) + 1;
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
        return counts;
    }
}
