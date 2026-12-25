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
    /// <summary>How long at least between two counts: the weight of a connection does not have to follow an import device by device.</summary>
    internal static readonly TimeSpan CountInterval = TimeSpan.FromSeconds(30);

    private volatile Dictionary<ConnectionId, int> _devices = [];
    private long _countedRevision = -1;
    private long _countedAt;
    private int _counting;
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

    /// <summary>
    /// The devices of a connection as last counted; 0 before the first count. The heartbeat asks, and a late heartbeat looks like a dead node, so the count runs
    /// beside it: one at a time, not more often than every <see cref="CountInterval"/>, and only when the registry changed.
    /// </summary>
    private int Devices(ConnectionId connection)
    {
        if (services.GetService<IRegistryReader>() is { } registry && Interlocked.CompareExchange(ref _counting, 1, 0) == 0)
        {
            var due = _countedRevision == -1 || Time.GetElapsedTime(_countedAt) >= CountInterval;
            if (due)
            {
                Counting = Task.Run(() => Recount(registry));
            }
            else
            {
                Volatile.Write(ref _counting, 0);
            }
        }

        return _devices.GetValueOrDefault(connection);
    }

    /// <summary>Gets the last count that was started (tests).</summary>
    internal Task Counting { get; private set; } = Task.CompletedTask;

    private TimeProvider Time => services.GetService<TimeProvider>() ?? TimeProvider.System;

    private void Recount(IRegistryReader registry)
    {
        try
        {
            var revision = registry.Revision;
            if (revision != _countedRevision)
            {
                _devices = Count(registry);
                _countedAt = Time.GetTimestamp();
                _countedRevision = revision;
            }
        }
        catch (InvalidOperationException)
        {
            // The registry is not loaded yet: the next question tries again.
        }
        finally
        {
            Volatile.Write(ref _counting, 0);
        }
    }

    internal static Dictionary<ConnectionId, int> Count(IRegistryReader registry)
    {
        var counts = new Dictionary<ConnectionId, int>();
        var connections = new Dictionary<ServerId, ConnectionId?>();

        // One page: the reader sorts all the devices again for each (100,000 devices: 7 s in pages of 1,000).
        foreach (var device in registry.QueryDevices(new DeviceQuery(), new PageRequest(int.MaxValue)).Items)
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

        return counts;
    }
}
