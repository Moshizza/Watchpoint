using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>JSON pointers (RFC 6901) over documents, and the secret placeholders of exports (spec CFG §10.1).</summary>
internal static class JsonPointers
{
    /// <summary>The placeholder of a secret an export leaves out.</summary>
    public const string SecretRequired = "$secretRequired";

    public static string Escape(string token) => token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    public static string Unescape(string token) => token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);

    public static IReadOnlyList<string> Tokens(string pointer) => [.. pointer.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Unescape)];

    /// <summary>Reads the value at a pointer.</summary>
    public static bool TryGet(JsonElement root, string pointer, out JsonElement value)
    {
        value = root;
        foreach (var token in Tokens(pointer))
        {
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(token, out var child))
            {
                value = child;
            }
            else if (value.ValueKind == JsonValueKind.Array && int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < value.GetArrayLength())
            {
                value = value[index];
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Sets the value at a pointer of an object, creating the objects on the way.</summary>
    public static void Set(JsonObject root, string pointer, JsonNode? value)
    {
        var tokens = Tokens(pointer);
        var parent = root;
        foreach (var token in tokens.Take(tokens.Count - 1))
        {
            if (parent[token] is not JsonObject child)
            {
                child = [];
                parent[token] = child;
            }

            parent = child;
        }

        parent[tokens[^1]] = value;
    }

    /// <summary>Removes the value at a pointer of an object, if present.</summary>
    public static void Remove(JsonObject root, string pointer)
    {
        var tokens = Tokens(pointer);
        JsonNode? parent = root;
        foreach (var token in tokens.Take(tokens.Count - 1))
        {
            parent = (parent as JsonObject)?[token];
        }

        (parent as JsonObject)?.Remove(tokens[^1]);
    }

    /// <summary>Calls <paramref name="visit"/> with the pointer of every string value.</summary>
    public static void EachString(JsonElement element, string path, Action<string, string> visit)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    EachString(property.Value, path + "/" + Escape(property.Name), visit);
                }

                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                {
                    EachString(item, path + "/" + i++.ToString(CultureInfo.InvariantCulture), visit);
                }

                break;
            case JsonValueKind.String:
                visit(path, element.GetString()!);
                break;
        }
    }

    /// <summary>A copy of a node where every string that is a mapped id (UUID text) is replaced by its target.</summary>
    public static JsonNode? RemapIds(JsonNode? node, IReadOnlyDictionary<Guid, Guid> map) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, RemapIds(p.Value, map)))),
        JsonArray array => new JsonArray([.. array.Select(item => RemapIds(item, map))]),
        JsonValue value when value.GetValueKind() == JsonValueKind.String
            && Guid.TryParseExact(value.GetValue<string>(), "D", out var id) && map.TryGetValue(id, out var target) => JsonValue.Create(target.ToString("D")),
        _ => node?.DeepClone(),
    };

    /// <summary>A copy of a document whose secret fields (objects with a <c>$secret…</c> member) are <c>{ "$secretRequired": true }</c>.</summary>
    public static JsonElement StripSecrets(JsonElement content)
    {
        if (!content.GetRawText().Contains("\"$secret", StringComparison.Ordinal))
        {
            return content;
        }

        return NodeJson.ToElement(Strip(JsonNode.Parse(content.GetRawText())));

        static JsonNode? Strip(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj when obj.Any(p => p.Key.StartsWith("$secret", StringComparison.Ordinal)):
                    return new JsonObject { [SecretRequired] = true };
                case JsonObject obj:
                    foreach (var (name, child) in obj.ToList())
                    {
                        obj[name] = Strip(child?.DeepClone());
                    }

                    return obj;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        array[i] = Strip(array[i]?.DeepClone());
                    }

                    return array;
                default:
                    return node;
            }
        }
    }

    /// <summary>The pointers of the <c>{ "$secretRequired": true }</c> placeholders of a document.</summary>
    public static IReadOnlyList<string> SecretPlaceholders(JsonElement content)
    {
        List<string> found = [];
        if (content.GetRawText().Contains("\"" + SecretRequired + "\"", StringComparison.Ordinal))
        {
            Collect(content, string.Empty, found);
        }

        return found;

        static void Collect(JsonElement element, string path, List<string> found)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object when element.TryGetProperty(SecretRequired, out _):
                    found.Add(path);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        Collect(property.Value, path + "/" + Escape(property.Name), found);
                    }

                    break;
                case JsonValueKind.Array:
                    var i = 0;
                    foreach (var item in element.EnumerateArray())
                    {
                        Collect(item, path + "/" + i++.ToString(CultureInfo.InvariantCulture), found);
                    }

                    break;
            }
        }
    }
}
