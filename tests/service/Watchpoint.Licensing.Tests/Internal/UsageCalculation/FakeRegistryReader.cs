using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Licensing.Tests.Internal.UsageCalculation;

/// <summary>Minimal <see cref="IRegistryReader"/> fake: only <see cref="QueryDevices"/> and <see cref="Changed"/> are used by <c>UsageCalculator</c>.</summary>
internal sealed class FakeRegistryReader : IRegistryReader
{
    public List<Device> Devices { get; } = [];

    public long Revision => 1;

    public Site Site { get; set; } = new(SiteId.New(), new LocalizedName("Main site", new Dictionary<string, string>()), "Africa/Casablanca", 1);

    public Result<Location> GetLocation(LocationId id) => throw new NotSupportedException();

    public IReadOnlyList<Location> GetLocationTree() => throw new NotSupportedException();

    public IReadOnlyList<Location> GetAncestors(LocationId id) => throw new NotSupportedException();

    public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

    public Result<Device> GetDevice(DeviceId id) => Devices.FirstOrDefault(d => d.Id == id) is { } device
        ? device : Kernel.Results.Error.Create(ErrorKind.NotFound, "registry.device.not_found");

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) => throw new NotSupportedException();

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => throw new NotSupportedException();

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => throw new NotSupportedException();

    public Result<DeviceLink> GetLink(LinkId id) => throw new NotSupportedException();

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filtered = Devices.Where(d => (query.Enabled is not { } e || d.Enabled == e) && (query.Orphaned is not { } o || d.Orphaned == o)).ToList();
        return new Page<Device>(filtered, null);
    }

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<Tag> GetTags() => throw new NotSupportedException();

    public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => throw new NotSupportedException();

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();

    public event EventHandler<RegistryChangedEventArgs>? Changed;

    public void RaiseChanged() => Changed?.Invoke(this, new RegistryChangedEventArgs(new RegistryChangeBatch([]), new Watchpoint.Registry.Contracts.ChangeContext(null, "test")));

    public static Device MakeDevice(bool enabled = true, bool orphaned = false, TypeRef? type = null) => new(
        DeviceId.New(),
        type ?? new TypeRef(TypeId.FromTrusted("ac.door"), new Watchpoint.Model.Documents.SemVersion(1, 0, 0)),
        ServerId.New(),
        ParentId: null,
        NativeId: Guid.NewGuid().ToString(),
        DisplayName: null,
        VendorName: "Vendor",
        LocationId: LocationId.New(),
        Tags: [],
        Attributes: new Dictionary<string, Watchpoint.Kernel.Values.WpValue>(),
        CustomFields: new Dictionary<CustomFieldId, Watchpoint.Kernel.Values.WpValue>(),
        UnsupportedCaps: new HashSet<CapabilityId>(),
        Geometry: null,
        Enabled: enabled,
        Maintenance: false,
        Orphaned: orphaned,
        CreatedAt: DateTimeOffset.UtcNow,
        Version: 1);
}
