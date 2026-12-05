using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Contracts;

/// <summary>The JSON form of a <see cref="ConfigBundle"/> (spec CFG §10.1), written and read without reflection.</summary>
public static class ConfigBundleJson
{
    /// <summary>Writes a bundle.</summary>
    /// <param name="bundle">The bundle.</param>
    /// <returns>The UTF-8 JSON.</returns>
    public static byte[] Write(ConfigBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("format", ConfigBundle.FormatName);
            writer.WriteNumber("version", ConfigBundle.FormatVersion);
            writer.WriteString("exportedAt", bundle.ExportedAt.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteStartObject("site");
            writer.WriteString("id", bundle.Site.Id);
            writer.WriteString("name", bundle.Site.Name);
            writer.WriteEndObject();
            writer.WriteStartArray("objects");
            foreach (var obj in bundle.Objects)
            {
                writer.WriteStartObject();
                writer.WriteString("type", obj.Type);
                writer.WriteString("id", obj.Id);
                writer.WriteNumber("version", obj.Version);
                writer.WritePropertyName("content");
                obj.Content.WriteTo(writer);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Reads a bundle.</summary>
    /// <param name="utf8Json">The UTF-8 JSON.</param>
    /// <returns>The bundle, or <c>config.import.invalid_bundle</c> (args <c>reason</c>: <c>json</c>, <c>format</c>, <c>version</c>, <c>objects</c>, <c>object</c> with <c>index</c>).</returns>
    public static Result<ConfigBundle> Parse(ReadOnlyMemory<byte> utf8Json)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8Json);
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return Invalid("json");
        }
    }

    /// <summary>Reads a bundle.</summary>
    /// <param name="root">The JSON.</param>
    /// <returns>The bundle, or <c>config.import.invalid_bundle</c>.</returns>
    public static Result<ConfigBundle> Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String
            || format.GetString() != ConfigBundle.FormatName)
        {
            return Invalid("format");
        }

        if (!root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number) || number != ConfigBundle.FormatVersion)
        {
            return Invalid("version");
        }

        if (!root.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array)
        {
            return Invalid("objects");
        }

        var exportedAt = root.TryGetProperty("exportedAt", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var time) ? time : default;
        var site = new BundleSite(Guid.Empty, string.Empty);
        if (root.TryGetProperty("site", out var siteElement) && siteElement.ValueKind == JsonValueKind.Object)
        {
            site = new BundleSite(
                siteElement.TryGetProperty("id", out var siteId) && siteId.ValueKind == JsonValueKind.String && siteId.TryGetGuid(out var guid) ? guid : Guid.Empty,
                siteElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : string.Empty);
        }

        List<BundleObject> list = [];
        var index = 0;
        foreach (var item in objects.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var objectId)
                || !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object)
            {
                return Invalid("object", index);
            }

            var objectVersion = item.TryGetProperty("version", out var v) && v.TryGetInt64(out var n) ? n : 0;
            list.Add(new BundleObject(type.GetString()!, objectId, objectVersion, content.Clone()));
            index++;
        }

        return new ConfigBundle(exportedAt, site, list);
    }

    private static Error Invalid(string reason, int? index = null) => index is { } i
        ? Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidBundle, ("reason", reason), ("index", i))
        : Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidBundle, ("reason", reason));
}
