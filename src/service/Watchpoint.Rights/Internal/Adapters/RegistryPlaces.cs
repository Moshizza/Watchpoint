using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Rights.Internal.Adapters;

/// <summary>
/// Where the objects of the registry are, as targets of a grant (spec RGT §6.2): the one rule behind changes through a draft (<see cref="ConfigurationAuthorizer"/>) and
/// direct writes (<see cref="RegistryWriteAuthorizer"/>).
/// </summary>
internal sealed class RegistryPlaces(IRegistryReader registry)
{
    /// <summary>Locations nest far less deep; a change with a cycle ends here (and is refused by the registry's own rules).</summary>
    private const int MaxDepth = 64;

    /// <summary>Gets no place on the site: only a site-wide grant covers it.</summary>
    public static AuthorizationTarget Site { get; } = new AuthorizationTarget.System();

    public static AuthorizationTarget.Device On(DeviceId device) => new(device);

    public static AuthorizationTarget.WholeLocation Whole(LocationId location) => new(location);

    /// <summary>A device by which something is placed; one nobody knows has no place.</summary>
    public AuthorizationTarget At(DeviceId? device) => device is { } id && registry.GetDevice(id).IsSuccess ? On(id) : Site;

    /// <summary>The first live location at or above one: a location that the change creates is where its parent is.</summary>
    /// <param name="location">The location.</param>
    /// <param name="createdParent">The parent of a location the change creates.</param>
    /// <returns>The place.</returns>
    public AuthorizationTarget At(LocationId? location, Func<LocationId, LocationId?> createdParent)
    {
        for (var depth = 0; location is { } id && depth < MaxDepth; depth++)
        {
            if (registry.GetLocation(id).IsSuccess)
            {
                return Whole(id);
            }

            location = createdParent(id);
        }

        return Site;
    }

    public IEnumerable<DeviceLink> Links() => Devices(new DeviceQuery()).SelectMany(d => registry.GetLinks(d.Id, null, LinkDirection.Outgoing));

    public IEnumerable<Device> Devices(DeviceQuery query)
    {
        var page = new PageRequest(1000);
        while (true)
        {
            var devices = registry.QueryDevices(query, page);
            foreach (var device in devices.Items)
            {
                yield return device;
            }

            if (devices.NextCursor is not { } next)
            {
                yield break;
            }

            page = new PageRequest(1000, next);
        }
    }
}
