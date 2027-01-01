using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scheduling;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>
/// What the names in a script stand for (SCR §7): an id, or the name a thing has at the site in its default language. A name of more
/// than one is refused, not guessed, and what the identity may not see is not there.
/// </summary>
internal sealed class SiteNames(IRegistryReader registry, ICalendarService calendars)
{
    /// <summary>The names kept until the registry changes: looking for a device goes through all of them.</summary>
    private const int MaxKept = 10_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, IReadOnlyList<DeviceId>> _devices = new(StringComparer.Ordinal);
    private long _revision = -1;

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

    /// <summary>Finds a calendar.</summary>
    /// <param name="text">Its id or its key.</param>
    /// <returns>Its key.</returns>
    public Result<string> Calendar(string text) =>
        calendars.GetAll().FirstOrDefault(c => CalendarId.TryParse(text, out var id) ? c.Id == id : c.Key == text) is { } calendar ? calendar.Key : NotFound(text);

    /// <summary>The name of a device as scripts read it: that of the default language.</summary>
    /// <param name="device">The device.</param>
    /// <returns>The name.</returns>
    public static string NameOf(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.DisplayName?.Default ?? device.VendorName;
    }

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

    private static Error Ambiguous(string name) => Error.Conflict(ScriptErrors.ApiAmbiguousName, ("name", name));

    private IReadOnlyList<DeviceId> Named(string name)
    {
        var revision = registry.Revision;
        lock (_gate)
        {
            if (_revision == revision && _devices.TryGetValue(name, out var kept))
            {
                return kept;
            }
        }

        List<DeviceId> found = [];
        string? cursor = null;
        do
        {
            var page = registry.QueryDevices(new DeviceQuery(Text: name), new PageRequest(PageRequest.MaxLimit, cursor));
            found.AddRange(page.Items.Where(d => NameOf(d) == name).Select(d => d.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        lock (_gate)
        {
            if (_revision != revision || _devices.Count >= MaxKept)
            {
                _devices.Clear();
                _revision = revision;
            }

            _devices[name] = found;
        }

        return found;
    }
}
