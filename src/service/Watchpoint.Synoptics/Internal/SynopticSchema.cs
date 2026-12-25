using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Watchpoint.Synoptics.Internal;

/// <summary>A place of a document that does not satisfy the schema.</summary>
internal sealed record SchemaViolation(string Path, string Keyword);

/// <summary>
/// <c>schemas/synoptic.schema.json</c> as the server applies it: the document without its elements, then each element against
/// the definition of its type, so that a large plan is checked in time and a problem names the field and not every type.
/// </summary>
internal static class SynopticSchema
{
    public const int MaxViolations = 100;

    private static readonly Lazy<Schemas> _schemas = new(Build);

    public static IReadOnlyList<SchemaViolation> ValidateDocument(JsonElement document)
    {
        List<SchemaViolation> violations = [];
        var schemas = _schemas.Value;
        Add(violations, schemas.Shell, document, string.Empty);
        if (document.ValueKind != JsonValueKind.Object || !document.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
        {
            return violations;
        }

        var index = 0;
        foreach (var element in elements.EnumerateArray())
        {
            if (violations.Count >= MaxViolations)
            {
                break;
            }

            var path = "/elements/" + index++;
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || !schemas.Elements.TryGetValue(type.GetString()!, out var schema))
            {
                violations.Add(new SchemaViolation(path + "/type", "enum"));
                continue;
            }

            Add(violations, schema, element, path);
        }

        return violations;
    }

    public static IReadOnlyList<SchemaViolation> ValidateSmartSymbol(JsonElement document)
    {
        List<SchemaViolation> violations = [];
        Add(violations, _schemas.Value.SmartSymbol, document, string.Empty);
        return violations;
    }

    private static void Add(List<SchemaViolation> violations, JsonSchema schema, JsonElement instance, string prefix)
    {
        if (schema.Evaluate(instance).IsValid)
        {
            return;
        }

        var results = schema.Evaluate(instance, new EvaluationOptions { OutputFormat = OutputFormat.List });
        var found = (results.Details ?? [])
            .Where(d => !d.IsValid && d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Keys.Select(k => new SchemaViolation(prefix + d.InstanceLocation, k.Length == 0 ? "additionalProperties" : k)))
            .DistinctBy(v => v.Path)
            .OrderBy(v => v.Path, StringComparer.Ordinal)
            .Take(MaxViolations - violations.Count)
            .ToList();
        violations.AddRange(found.Count > 0 ? found : [new SchemaViolation(prefix, "schema")]);
    }

    private static Schemas Build()
    {
        using var stream = typeof(SynopticSchema).Assembly.GetManifestResourceStream("synoptic.schema.json")!;
        var root = JsonNode.Parse(stream)!.AsObject();
        var definitions = root["$defs"]!.AsObject();

        // Each with the definitions it reaches only: building them is most of the cost of the first validation.
        JsonSchema Definition(string name) => Schema(new JsonObject
        {
            ["$defs"] = Reached(definitions, name),
            ["$ref"] = "#/$defs/" + name,
        });

        var shell = root.DeepClone().AsObject();
        shell.Remove("$id");
        shell["properties"]!["elements"] = new JsonObject { ["type"] = "array" };
        var used = shell["$defs"]!.AsObject();
        foreach (var unused in used.Select(d => d.Key).Where(k => k == "element" || k.StartsWith("element-", StringComparison.Ordinal)).ToList())
        {
            used.Remove(unused);
        }
        var elements = definitions.Select(d => d.Key).Where(k => k.StartsWith("element-", StringComparison.Ordinal))
            .ToDictionary(k => k["element-".Length..], Definition, StringComparer.Ordinal);
        return new Schemas(Schema(shell), Definition("smartSymbol"), elements);
    }

    private static JsonObject Reached(JsonObject definitions, string name)
    {
        JsonObject reached = [];
        Queue<string> next = new([name]);
        while (next.TryDequeue(out var current))
        {
            if (!reached.ContainsKey(current))
            {
                reached[current] = definitions[current]!.DeepClone();
                foreach (var reference in References(definitions[current]!))
                {
                    next.Enqueue(reference);
                }
            }
        }

        return reached;
    }

    private static IEnumerable<string> References(JsonNode node) => node switch
    {
        JsonObject o => o.SelectMany(p => p.Key == "$ref" ? [p.Value!.GetValue<string>()["#/$defs/".Length..]] : p.Value is null ? [] : References(p.Value)),
        JsonArray a => a.OfType<JsonNode>().SelectMany(References),
        _ => [],
    };

    private static JsonSchema Schema(JsonObject schema) => JsonSchema.FromText(schema.ToJsonString(), new BuildOptions { SchemaRegistry = new SchemaRegistry() });

    private sealed record Schemas(JsonSchema Shell, JsonSchema SmartSymbol, IReadOnlyDictionary<string, JsonSchema> Elements);
}
