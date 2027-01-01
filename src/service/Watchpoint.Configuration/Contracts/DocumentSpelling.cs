using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Internal;

namespace Watchpoint.Configuration.Contracts;

/// <summary>Brings a document to the spelling its type writes (<see cref="IConfigurableObjectType.Respell"/>).</summary>
public static class DocumentSpelling
{
    /// <summary>
    /// Takes the case of the texts from the same document as its type writes it. Nothing else changes: what the type does not know, leaves out or adds stays as it is in
    /// <paramref name="content"/>.
    /// </summary>
    /// <param name="content">The document.</param>
    /// <param name="write">Reads the document and writes it again; throws when it cannot be read.</param>
    /// <returns>The document.</returns>
    public static JsonElement Take(JsonElement content, Func<JsonElement, JsonElement> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (content.ValueKind != JsonValueKind.Object)
        {
            return content;
        }

        JsonElement written;
        try
        {
            written = write(content);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or FormatException)
        {
            return content; // The check of the draft says what is wrong with it.
        }

        if (!Differs(content, written))
        {
            return content;
        }

        return NodeJson.ToElement(Of(content, written));
    }

    private static bool Differs(JsonElement content, JsonElement written) => (content.ValueKind, written.ValueKind) switch
    {
        (JsonValueKind.Object, JsonValueKind.Object) => content.EnumerateObject().Any(p => written.TryGetProperty(p.Name, out var other) && Differs(p.Value, other)),
        (JsonValueKind.Array, JsonValueKind.Array) => content.GetArrayLength() == written.GetArrayLength() && content.EnumerateArray().Zip(written.EnumerateArray()).Any(p => Differs(p.First, p.Second)),
        (JsonValueKind.String, JsonValueKind.String) => IsOtherCase(content.GetString(), written.GetString()),
        _ => false,
    };

    private static JsonNode? Of(JsonElement content, JsonElement written)
    {
        switch (content.ValueKind, written.ValueKind)
        {
            case (JsonValueKind.Object, JsonValueKind.Object):
                var o = new JsonObject();
                foreach (var property in content.EnumerateObject())
                {
                    o[property.Name] = written.TryGetProperty(property.Name, out var other) ? Of(property.Value, other) : Node(property.Value);
                }

                return o;
            case (JsonValueKind.Array, JsonValueKind.Array) when content.GetArrayLength() == written.GetArrayLength():
                return new JsonArray([.. content.EnumerateArray().Zip(written.EnumerateArray(), Of)]);
            case (JsonValueKind.String, JsonValueKind.String) when IsOtherCase(content.GetString(), written.GetString()):
                return Node(written);
            default:
                return Node(content);
        }
    }

    private static JsonNode? Node(JsonElement element) => JsonNode.Parse(element.GetRawText());

    private static bool IsOtherCase(string? text, string? other) => text != other && string.Equals(text, other, StringComparison.OrdinalIgnoreCase);
}
