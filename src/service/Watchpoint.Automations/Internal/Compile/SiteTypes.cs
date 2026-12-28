using Watchpoint.Automations.Internal.Document;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Automations.Internal.Compile;

/// <summary>The devices and device types a selector means now.</summary>
/// <param name="registry">The devices.</param>
/// <param name="catalog">The types.</param>
internal sealed class SiteTypes(IRegistryReader registry, ITypeCatalog catalog)
{
    /// <summary>The devices of a query, all pages.</summary>
    /// <param name="query">The query.</param>
    /// <returns>The devices.</returns>
    public IReadOnlyList<Device> Devices(DeviceQuery query)
    {
        List<Device> devices = [];
        string? cursor = null;
        do
        {
            var page = registry.QueryDevices(query, new PageRequest(PageRequest.MaxLimit, cursor));
            devices.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return devices;
    }

    /// <summary>A device.</summary>
    /// <param name="id">The device.</param>
    /// <returns>The device, or <see langword="null"/>.</returns>
    public Device? Find(Kernel.Ids.DeviceId id) => registry.GetDevice(id).TryGetValue(out var device, out _) ? device : null;

    /// <summary>What a camera has.</summary>
    public static readonly CapabilityId VideoSource = CapabilityId.FromTrusted("videoSource");

    /// <summary>The cameras that view a device (REG §4), by name.</summary>
    /// <param name="device">The device.</param>
    /// <returns>The cameras that are in use.</returns>
    public IReadOnlyList<Device> CamerasOf(Kernel.Ids.DeviceId device) => [.. registry.GetLinks(device, LinkKind.CameraViews, LinkDirection.Incoming).Select(l => Find(l.From)).OfType<Device>()
        .Where(d => d.Enabled).OrderBy(d => (d.DisplayName?.Default ?? d.VendorName), StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Id.Value)];

    /// <summary>The definition of the type of a device.</summary>
    /// <param name="device">The device.</param>
    /// <returns>The definition, or <see langword="null"/>.</returns>
    public DeviceTypeDefinition? Of(Device device) => catalog.Get(device.Type).TryGetValue(out var type, out _) ? type : null;

    /// <summary>
    /// The types a selector can mean: those of the devices found when it names places or devices, else every type it names. The same when no
    /// device is there yet.
    /// </summary>
    /// <param name="selector">The selector.</param>
    /// <returns>The types.</returns>
    public IReadOnlyList<DeviceTypeDefinition> InScope(DeviceSelector selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (selector.Devices is not null || selector.Locations is not null || selector.Servers is not null || selector.TagsAll is not null || selector.TagsAny is not null)
        {
            var found = Devices(selector.Widest()).Select(d => d.Type).Distinct().Select(t => catalog.Get(t).TryGetValue(out var type, out _) ? type : null)
                .OfType<DeviceTypeDefinition>().ToList();
            if (found.Count > 0)
            {
                return found;
            }
        }

        return [.. All().Where(t => (selector.Types is not { } types || types.Any(t.IsA)) && (selector.Categories is not { } categories || categories.Contains(t.Category)))];
    }

    /// <summary>Every device type.</summary>
    /// <returns>The types.</returns>
    public IReadOnlyList<DeviceTypeDefinition> All() => catalog.List(new TypeQuery(Role: TypeRole.Device));
}
