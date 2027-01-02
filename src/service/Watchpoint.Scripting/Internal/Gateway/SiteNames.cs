using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>
/// What the names in a script stand for (SCR §7): an id, or the name a thing has at the site in its default language. A name of more
/// than one is refused, not guessed, and what the identity may not see is not there.
/// </summary>
internal sealed class SiteNames(IRegistryReader registry)
{
    private readonly Lock _gate = new();

    /// <summary>The names of all devices, made once for each revision of the registry.</summary>
    private (long Revision, ILookup<string, DeviceId> Names)? _table;

    /// <summary>Finds a device.</summary>
    /// <param name="reference">A name, an id, or an object with an id.</param>
    /// <param name="sight">What the identity sees.</param>
    /// <returns>The device.</returns>
    public Result<Device> Device(JsonElement reference, IVisibleScope sight)
    {
        var text = reference.ValueKind == JsonValueKind.Object ? reference.GetProperty("id").GetString()! : reference.GetString()!;
        if (DeviceId.TryParse(text, out var id))
        {
            return Sees(sight, id) && registry.GetDevice(id).TryGetValue(out var device, out _) ? device : NotFound(text);
        }

        var seen = Named(text).Where(d => Sees(sight, d)).ToList();
        return seen.Count switch
        {
            0 => NotFound(text),
            1 => registry.GetDevice(seen[0]).TryGetValue(out var device, out _) ? device : NotFound(text),
            _ => Ambiguous(text),
        };
    }

    /// <summary>Finds a place.</summary>
    /// <param name="text">Its id, its name, or its name behind those of the places around it: <c>Building A/Floor 1</c>.</param>
    /// <param name="sight">What the identity sees: a place counts when it sees that one, or one in it.</param>
    /// <returns>The place.</returns>
    public Result<LocationId> Location(string text, IVisibleScope sight)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(sight);
        var all = registry.GetLocationTree();
        var byId = all.ToDictionary(l => l.Id);
        var found = (LocationId.TryParse(text, out var id) ? all.Where(l => l.Id == id) : all.Where(l => IsNamed(l, text))).Where(Seen).Take(2).ToList();
        return found.Count switch
        {
            0 => NotFound(text),
            1 => found[0].Id,
            _ => Ambiguous(text),
        };

        bool IsNamed(Location location, string name) => name == location.Name.Default
            || (location.ParentId is { } parent && name.EndsWith("/" + location.Name.Default, StringComparison.Ordinal)
                && byId.TryGetValue(parent, out var around) && IsNamed(around, name[..^(location.Name.Default.Length + 1)]));

        bool Seen(Location location) => sight.IsEverything
            || sight.Locations?.Any(l => l == location.Id || registry.GetAncestors(l).Any(a => a.Id == location.Id)) == true;
    }

    /// <summary>Finds a tag.</summary>
    /// <param name="text">Its id or its key.</param>
    /// <returns>The tag.</returns>
    public Result<TagId> Tag(string text) =>
        registry.GetTags().FirstOrDefault(t => TagId.TryParse(text, out var id) ? t.Id == id : t.Key == text) is { } tag ? tag.Id : NotFound(text);

    /// <summary>The name of a device as scripts read it: that of the default language.</summary>
    /// <param name="device">The device.</param>
    /// <returns>The name.</returns>
    public static string NameOf(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.DisplayName?.Default ?? device.VendorName;
    }

    /// <summary>A device as an <c>EntityInfo</c>.</summary>
    /// <param name="id">The device.</param>
    /// <returns>It; without a name when it is gone.</returns>
    public ScriptEntity Describe(DeviceId id) => registry.GetDevice(id).TryGetValue(out var device, out _)
        ? new ScriptEntity("device", id.Value.ToString("D"), NameOf(device), device.Type.Id.Value, device.LocationId.Value)
        : new ScriptEntity("device", id.Value.ToString("D"), string.Empty, string.Empty, null);

    /// <summary>Whether the identity sees a device.</summary>
    /// <param name="sight">What it sees.</param>
    /// <param name="device">The device.</param>
    /// <returns>Whether it does.</returns>
    public static bool Sees(IVisibleScope sight, DeviceId device)
    {
        ArgumentNullException.ThrowIfNull(sight);
        return sight.IsEverything || sight.Devices?.Contains(device) == true;
    }

    /// <summary>Nothing has this name, as far as the identity may know.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The error.</returns>
    public static Error NotFound(string name) => Error.NotFound(ScriptErrors.ApiNotFound, ("name", name));

    /// <summary>More than one thing has this name.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The error.</returns>
    public static Error Ambiguous(string name) => Error.Conflict(ScriptErrors.ApiAmbiguousName, ("name", name));

    private IReadOnlyList<DeviceId> Named(string name)
    {
        lock (_gate)
        {
            // Read before the devices: a change while the table is made makes the next call make a new one.
            var revision = registry.Revision;
            if (_table is not { } table || table.Revision != revision)
            {
                _table = table = (revision, registry.QueryDevices(new DeviceQuery(), new PageRequest(int.MaxValue)).Items.ToLookup(NameOf, d => d.Id, StringComparer.Ordinal));
            }

            return [.. table.Names[name]];
        }
    }
}
