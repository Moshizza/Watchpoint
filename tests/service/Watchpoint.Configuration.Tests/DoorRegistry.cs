using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Tests;

/// <summary>A registry of doors, their servers and custom fields.</summary>
internal sealed class DoorRegistry : IRegistryReader
{
    public IReadOnlyList<CustomFieldDefinition> Fields { get; set; } = [];

    public IReadOnlyList<Device> Devices { get; set; } = [];

    public IReadOnlyList<Location> Locations { get; set; } = [];

    public IReadOnlyList<Server> Servers { get; set; } = [];

    public event EventHandler<RegistryChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public long Revision => 1;

    public Site Site { get; } = new(SiteId.From(Guid.Parse("00000000-0000-7000-8000-0000000000aa")), LocalizedName.Of("Site"), "Europe/Paris", 1);

    public Result<Device> GetDevice(DeviceId id) => Devices.FirstOrDefault(d => d.Id == id) is { } device ? device : RegistryErrors.DeviceNotFound(id.Value.ToString());

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page) => new(Devices, null);

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => [.. Fields.Where(f => f.Target == target)];

    public Result<Location> GetLocation(LocationId id) => Locations.FirstOrDefault(l => l.Id == id) is { } location ? location : RegistryErrors.LocationNotFound(id.Value.ToString());

    public IReadOnlyList<Location> GetLocationTree() => Locations;

    public IReadOnlyList<Location> GetAncestors(LocationId id) => throw new NotSupportedException();

    public Result<Server> GetServer(ServerId id) => Servers.FirstOrDefault(s => s.Id == id) is { } server ? server : RegistryErrors.ServerNotFound(id.Value.ToString());

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) =>
        Devices.FirstOrDefault(d => d.ServerId == server && d.NativeId == nativeId) is { } device ? device : RegistryErrors.DeviceNotFound(nativeId);

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => [.. Servers.Where(s => s.ConnectionId == connection)];

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => throw new NotSupportedException();

    public Result<DeviceLink> GetLink(LinkId id) => throw new NotSupportedException();

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<Tag> Tags { get; set; } = [];

    /// <summary>How many times all the tags were read.</summary>
    public int TagLists { get; set; }

    public IReadOnlyList<Tag> GetTags()
    {
        TagLists++;
        return Tags;
    }

    public Result<Tag> GetTag(TagId id) => Tags.FirstOrDefault(t => t.Id == id) is { } tag ? tag : RegistryErrors.TagNotFound(id.Value.ToString());

    public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();
}
