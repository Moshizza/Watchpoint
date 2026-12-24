using System.Text.Json;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>The stored form, the merge and the bounds of a device's geometry (REG §4).</summary>
internal static class DeviceGeometries
{
    /// <summary>Reads the stored JSON; the GeoJSON point of older versions (<c>[longitude, latitude]</c>) as latitude and longitude.</summary>
    public static DeviceGeometry? Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!root.TryGetProperty("Coordinates", out var coordinates))
        {
            return Normalize(root.Deserialize<DeviceGeometry>());
        }

        return coordinates.ValueKind == JsonValueKind.Array && coordinates.GetArrayLength() >= 2
            ? new DeviceGeometry(Latitude: coordinates[1].GetDouble(), Longitude: coordinates[0].GetDouble())
            : null;
    }

    /// <summary>A geometry without any member is no geometry.</summary>
    public static DeviceGeometry? Normalize(DeviceGeometry? geometry) => geometry == new DeviceGeometry() ? null : geometry;

    public static DeviceGeometry? Merge(DeviceGeometry? current, DeviceGeometryPatch? patch)
    {
        if (patch is null)
        {
            return null;
        }

        var from = current ?? new DeviceGeometry();
        return Normalize(new DeviceGeometry(
            Of(patch.Latitude, from.Latitude),
            Of(patch.Longitude, from.Longitude),
            Of(patch.Azimuth, from.Azimuth),
            Of(patch.FieldOfView, from.FieldOfView),
            Of(patch.Range, from.Range)));

        static double? Of(Optional<double?> member, double? was) => member.IsSpecified ? member.Value : was;
    }
}
