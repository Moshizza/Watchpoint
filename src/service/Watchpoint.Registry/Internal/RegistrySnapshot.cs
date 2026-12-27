using System.Collections.Concurrent;
using System.Collections.Frozen;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

internal sealed class RegistrySnapshot
{
    /// <summary>How many orders of the devices one snapshot keeps besides the usual one: whoever asks chooses the fields.</summary>
    private const int MaxOrders = 3;

    private readonly Lazy<DeviceOrder> _usualOrder;
    private readonly ConcurrentDictionary<string, Lazy<DeviceOrder>> _orders = new(StringComparer.Ordinal);

    public RegistrySnapshot(
        long revision,
        Site site,
        IReadOnlyDictionary<LocationId, Location> locations,
        IReadOnlyDictionary<TagFamilyId, TagFamily> tagFamilies,
        IReadOnlyDictionary<TagId, Tag> tags,
        IReadOnlyDictionary<ServerId, Server> servers,
        IReadOnlyDictionary<DeviceId, Device> devices,
        IReadOnlyList<DeviceLink> links,
        IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> customFields)
    {
        Revision = revision;
        Site = site;
        Locations = locations.ToFrozenDictionary();
        TagFamilies = tagFamilies.ToFrozenDictionary();
        Tags = tags.ToFrozenDictionary();
        Servers = servers.ToFrozenDictionary();
        Devices = devices.ToFrozenDictionary();
        Links = links;
        CustomFields = customFields.ToFrozenDictionary();

        _usualOrder = new Lazy<DeviceOrder>(() => new DeviceOrder(Devices.Values, DeviceQuery.DefaultSort, this));

        // Index: Root location
        RootLocation = Locations.Values.FirstOrDefault(l => l.ParentId == null);

        // Index: Locations by parent
        LocationsByParent = Locations.Values
            .Where(l => l.ParentId != null)
            .GroupBy(l => l.ParentId!.Value)
            .ToFrozenDictionary(g => g.Key, g => (IReadOnlyList<Location>)g.OrderBy(l => l.SortOrder).ThenBy(l => l.Name.Default, StringComparer.OrdinalIgnoreCase).ToList());

        // Index: whole tree ordered by path then sort order (IRegistryReader.GetLocationTree)
        LocationTree = Locations.Values.OrderBy(l => l.Path, StringComparer.Ordinal).ThenBy(l => l.SortOrder).ToList();

        // Index: Tag families by key
        TagFamiliesByKey = TagFamilies.Values
            .ToFrozenDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);

        // Index: Tags by family and key
        TagsByFamilyAndKey = Tags.Values
            .ToFrozenDictionary(t => (t.FamilyId, t.Key));

        // Index: Tags by family
        TagsByFamily = Tags.Values
            .GroupBy(t => t.FamilyId)
            .ToFrozenDictionary(g => g.Key, g => (IReadOnlyList<Tag>)g.OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase).ToList());

        // Index: Servers by connection
        ServersByConnection = Servers.Values
            .GroupBy(s => s.ConnectionId)
            .ToFrozenDictionary(g => g.Key, g => (IReadOnlyList<Server>)g.ToList());

        // Index: Servers by (ConnectionId, NativeId)
        ServersByConnectionAndNative = Servers.Values
            .ToFrozenDictionary(s => (s.ConnectionId, s.NativeId));

        // Index: Devices by (ServerId, NativeId)
        DevicesByServerAndNative = Devices.Values
            .ToFrozenDictionary(d => (d.ServerId, d.NativeId));

        // Index: Devices by parent
        DevicesByParent = Devices.Values
            .Where(d => d.ParentId != null)
            .GroupBy(d => d.ParentId!.Value)
            .ToFrozenDictionary(g => g.Key, g => (IReadOnlyList<Device>)g.ToList());

        // Index: Links by id
        LinksById = Links.ToFrozenDictionary(l => l.Id);

        // Index: Links outgoing (From) and incoming (To)
        LinksOutgoing = Links
            .GroupBy(l => l.From)
            .ToFrozenDictionary(g => g.Key, g => (IReadOnlyList<DeviceLink>)g.ToList());

        LinksIncoming = Links
            .GroupBy(l => l.To)
            .ToFrozenDictionary(g => g.Key, g => (IReadOnlyList<DeviceLink>)g.ToList());

        // Index: Custom fields by Target
        CustomFieldsByTarget = CustomFields.Values
            .GroupBy(cf => cf.Target)
            .ToFrozenDictionary(g => g.Key, g => (IReadOnlyList<CustomFieldDefinition>)g.OrderBy(cf => cf.Key, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>All devices in an order, sorted at the first question and kept with this snapshot.</summary>
    /// <param name="sort">The order.</param>
    /// <returns>The devices.</returns>
    public DeviceOrder Ordered(SortSpec sort)
    {
        var name = NameOf(sort);
        return name == NameOf(DeviceQuery.DefaultSort) ? _usualOrder.Value
            : _orders.TryGetValue(name, out var kept) ? kept.Value
            : _orders.Count >= MaxOrders ? new DeviceOrder(Devices.Values, sort, this)
            : _orders.GetOrAdd(name, _ => new Lazy<DeviceOrder>(() => new DeviceOrder(Devices.Values, sort, this))).Value;
    }

    private static string NameOf(SortSpec sort) => string.Join(',', sort.Fields.Select(f => f.Descending ? $"-{f.Name}" : f.Name));

    /// <summary>The registry revision after the batch that produced this snapshot (REG §5, §6 step 3).</summary>
    public long Revision { get; }
    public Site Site { get; }
    public Location? RootLocation { get; }
    public FrozenDictionary<LocationId, Location> Locations { get; }
    public FrozenDictionary<LocationId, IReadOnlyList<Location>> LocationsByParent { get; }
    public IReadOnlyList<Location> LocationTree { get; }
    public FrozenDictionary<TagFamilyId, TagFamily> TagFamilies { get; }
    public FrozenDictionary<string, TagFamily> TagFamiliesByKey { get; }
    public FrozenDictionary<TagId, Tag> Tags { get; }
    public FrozenDictionary<(TagFamilyId, string), Tag> TagsByFamilyAndKey { get; }
    public FrozenDictionary<TagFamilyId, IReadOnlyList<Tag>> TagsByFamily { get; }
    public FrozenDictionary<ServerId, Server> Servers { get; }
    public FrozenDictionary<ConnectionId, IReadOnlyList<Server>> ServersByConnection { get; }
    public FrozenDictionary<(ConnectionId, string), Server> ServersByConnectionAndNative { get; }
    public FrozenDictionary<DeviceId, Device> Devices { get; }
    public FrozenDictionary<(ServerId, string), Device> DevicesByServerAndNative { get; }
    public FrozenDictionary<DeviceId, IReadOnlyList<Device>> DevicesByParent { get; }
    public IReadOnlyList<DeviceLink> Links { get; }
    public FrozenDictionary<LinkId, DeviceLink> LinksById { get; }
    public FrozenDictionary<DeviceId, IReadOnlyList<DeviceLink>> LinksOutgoing { get; }
    public FrozenDictionary<DeviceId, IReadOnlyList<DeviceLink>> LinksIncoming { get; }
    public FrozenDictionary<CustomFieldId, CustomFieldDefinition> CustomFields { get; }
    public FrozenDictionary<CustomFieldTarget, IReadOnlyList<CustomFieldDefinition>> CustomFieldsByTarget { get; }
}
