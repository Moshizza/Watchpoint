using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>
/// All devices of one snapshot in one order. The snapshot keeps it (<see cref="RegistrySnapshot.Ordered"/>), so that the pages of one reading are not
/// sorted again and again. A cursor holds the place in the order, not only the device: the next page goes on there, also when that device was renamed
/// or deleted meanwhile.
/// </summary>
internal sealed class DeviceOrder
{
    private readonly SortSpec _sort;
    private readonly RegistrySnapshot _snapshot;
    private readonly Device[] _devices;

    public DeviceOrder(IEnumerable<Device> devices, SortSpec sort, RegistrySnapshot snapshot)
    {
        _sort = sort;
        _snapshot = snapshot;
        _devices = [.. devices];
        var places = Array.ConvertAll(_devices, PlaceOf);
        Array.Sort(places, _devices, Comparer<Place>.Create(Compare));
    }

    /// <summary>One page of the devices that match.</summary>
    /// <param name="matches">Which devices.</param>
    /// <param name="page">The page.</param>
    /// <returns>The page.</returns>
    public Page<Device> Read(Func<Device, bool> matches, PageRequest page)
    {
        var limit = Math.Max(1, page.Limit);
        var items = new List<Device>(Math.Min(limit, _devices.Length));
        for (var i = After(page.Cursor); i < _devices.Length; i++)
        {
            if (!matches(_devices[i]))
            {
                continue;
            }

            if (items.Count == limit)
            {
                return new Page<Device>(items, Write(PlaceOf(items[^1])));
            }

            items.Add(_devices[i]);
        }

        return new Page<Device>(items, null);
    }

    /// <summary>The first device after the place of a cursor; the beginning for a cursor that is none.</summary>
    private int After(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor) || Parse(cursor) is not { } place)
        {
            return 0;
        }

        var (low, high) = (0, _devices.Length);
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (Compare(PlaceOf(_devices[middle]), place) <= 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private Place PlaceOf(Device device)
    {
        var keys = new string[_sort.Fields.Count];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = _sort.Fields[i].Name switch
            {
                "type" => device.Type.Id.Value,
                "location" => _snapshot.Locations.TryGetValue(device.LocationId, out var location) ? location.Path : string.Empty,
                "createdAt" => device.CreatedAt.UtcTicks.ToString("D19", CultureInfo.InvariantCulture),
                _ => device.DisplayName?.Default ?? device.VendorName,
            };
        }

        return new Place(keys, device.Id);
    }

    private int Compare(Place a, Place b)
    {
        for (var i = 0; i < a.Keys.Length; i++)
        {
            if (StringComparer.OrdinalIgnoreCase.Compare(a.Keys[i], b.Keys[i]) is not 0 and var result)
            {
                return _sort.Fields[i].Descending ? -result : result;
            }
        }

        return a.Device.CompareTo(b.Device);
    }

    private static string Write(Place place) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes<string[]>([place.Device.ToString(), .. place.Keys]));

    private Place? Parse(string cursor)
    {
        try
        {
            return JsonSerializer.Deserialize<string?[]>(Base64Url.DecodeFromChars(cursor)) is [{ } device, .. var keys]
                && keys.Length == _sort.Fields.Count && Array.TrueForAll(keys, k => k is not null) && Guid.TryParse(device, out var id)
                ? new Place(keys!, DeviceId.From(id))
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private readonly record struct Place(string[] Keys, DeviceId Device);
}
