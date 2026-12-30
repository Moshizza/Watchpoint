using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>
/// What is under what while a batch is staged (REG §6), looked up once instead of once for each change: with 100,000 devices a walk over all of
/// them for each of 10,000 deletions holds the registry for 20 s. A deletion only takes away, so what was looked up stays true for what is still
/// there; any other change starts again (<see cref="Before"/>).
/// </summary>
internal sealed class StagedTree(
    Dictionary<LocationId, Location> locations,
    Dictionary<ServerId, Server> servers,
    Dictionary<DeviceId, Device> devices,
    List<DeviceLink> links)
{
    private ILookup<LocationId, LocationId>? _locationsIn;
    private ILookup<LocationId, ServerId>? _serversIn;
    private ILookup<LocationId, DeviceId>? _devicesIn;
    private ILookup<DeviceId, DeviceId>? _devicesUnder;
    private HashSet<LocationId>? _parents;
    private bool _devicesGone;

    /// <summary>Called before each change of the batch.</summary>
    public void Before(RegistryChange change)
    {
        if (change is not RegistryChange.DeleteDevice)
        {
            Finish();
        }

        if (change is not (RegistryChange.DeleteDevice or RegistryChange.DeleteLocation { ReassignTo: null }))
        {
            (_locationsIn, _serversIn, _devicesIn, _devicesUnder) = (null, null, null, null);
        }

        if (((change as RegistryChange.UpsertLocation)?.Location.ParentId ?? (change as RegistryChange.DeleteLocation)?.ReassignTo) is { } parent)
        {
            _parents?.Add(parent);
        }
    }

    /// <summary>The links of the deleted devices go with them. Called after the last change.</summary>
    public void Finish()
    {
        if (_devicesGone)
        {
            links.RemoveAll(l => !devices.ContainsKey(l.From) || !devices.ContainsKey(l.To));
            _devicesGone = false;
        }
    }

    public void Remove(DeviceId device) => _devicesGone |= devices.Remove(device);

    /// <summary>Whether a location can have others in it; never false when it has.</summary>
    public bool MayHaveLocationsIn(LocationId location) =>
        (_parents ??= locations.Values.Where(l => l.ParentId is not null).Select(l => l.ParentId!.Value).ToHashSet()).Contains(location);

    public List<Location> LocationsIn(LocationId location) =>
        StillThere(_locationsIn ??= locations.Values.Where(l => l.ParentId is not null).ToLookup(l => l.ParentId!.Value, l => l.Id), location, locations);

    public List<Server> ServersIn(LocationId location) => StillThere(_serversIn ??= servers.Values.ToLookup(s => s.LocationId, s => s.Id), location, servers);

    public List<Device> DevicesIn(LocationId location) => StillThere(_devicesIn ??= devices.Values.ToLookup(d => d.LocationId, d => d.Id), location, devices);

    public List<Device> DevicesUnder(DeviceId device) =>
        StillThere(_devicesUnder ??= devices.Values.Where(d => d.ParentId is not null).ToLookup(d => d.ParentId!.Value, d => d.Id), device, devices);

    private static List<TValue> StillThere<TParent, TKey, TValue>(ILookup<TParent, TKey> under, TParent parent, Dictionary<TKey, TValue> staged)
        where TKey : notnull =>
        [.. under[parent].Where(staged.ContainsKey).Select(id => staged[id])];
}
