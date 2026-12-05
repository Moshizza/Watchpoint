using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Events.Internal.Live;

/// <summary>A source snapshot with the type needed to look up personal data fields.</summary>
/// <param name="Source">The snapshot.</param>
/// <param name="Type">The device or server type.</param>
internal sealed record ResolvedSource(EventSource Source, TypeRef Type);

/// <summary>Resolves the source snapshot of a record from the registry.</summary>
internal interface IEventSourceResolver
{
    /// <summary>Resolves a device.</summary>
    /// <param name="device">The device.</param>
    /// <returns>The snapshot, or <see langword="null"/> when the device is unknown.</returns>
    ResolvedSource? ForDevice(DeviceId device);

    /// <summary>Resolves a server.</summary>
    /// <param name="server">The server.</param>
    /// <returns>The snapshot, or <see langword="null"/> when the server is unknown.</returns>
    ResolvedSource? ForServer(ServerId server);
}

/// <summary>Resolves sources from the in-memory registry.</summary>
internal sealed class RegistryEventSourceResolver(IRegistryReader registry) : IEventSourceResolver
{
    public ResolvedSource? ForDevice(DeviceId device)
    {
        if (!registry.GetDevice(device).TryGetValue(out var found, out _))
        {
            return null;
        }

        var e = registry.GetEnrichment(device);
        List<LocationId> path = [.. registry.GetAncestors(e.LocationId).Select(l => l.Id), e.LocationId];
        return new ResolvedSource(
            new EventSource(device.Value, false, e.DisplayNameDefault, found.Type.Id.Value, e.LocationId, e.LocationNames, e.ServerId, e.TagKeys) { LocationPath = path },
            found.Type);
    }

    public ResolvedSource? ForServer(ServerId server)
    {
        if (!registry.GetServer(server).TryGetValue(out var found, out _))
        {
            return null;
        }

        List<LocationId> path = [.. registry.GetAncestors(found.LocationId).Select(l => l.Id), found.LocationId];
        List<string> names = [];
        foreach (var id in path)
        {
            if (registry.GetLocation(id).TryGetValue(out var location, out _))
            {
                names.Add(location.Name.Default);
            }
        }

        var tags = registry.GetTags().Where(t => found.Tags.Contains(t.Id)).Select(t => t.Key).ToList();
        return new ResolvedSource(
            new EventSource(server.Value, true, found.DisplayName?.Default ?? found.VendorName, found.Type.Id.Value, found.LocationId, names, server, tags) { LocationPath = path },
            found.Type);
    }
}
