using System.Collections.Frozen;
using System.Text.Json;
using Json.Schema;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>The schemas of the arguments of every method and trigger, made from <c>watchpoint.d.ts</c> by <c>tools/script-api-schemas</c>.</summary>
internal sealed class ScriptSchemas
{
    private const int MaxViolations = 10;

    private static readonly EvaluationOptions _list = new() { OutputFormat = OutputFormat.List };

    private readonly FrozenDictionary<string, JsonSchema> _methods;
    private readonly FrozenDictionary<string, JsonSchema> _triggers;

    public ScriptSchemas()
    {
        using var stream = typeof(ScriptSchemas).Assembly.GetManifestResourceStream("Watchpoint.Scripting.schemas.json")!;
        using var document = JsonDocument.Parse(stream);
        _methods = Read(document.RootElement.GetProperty("methods"));
        _triggers = Read(document.RootElement.GetProperty("triggers"));
    }

    /// <summary>Gets the methods the declarations name.</summary>
    public IEnumerable<string> Methods => _methods.Keys;

    /// <summary>Checks the arguments of a method.</summary>
    /// <param name="method">The method.</param>
    /// <param name="arguments">The list of arguments.</param>
    /// <returns>What does not fit; empty when everything does.</returns>
    public IReadOnlyList<FieldError> Method(string method, JsonElement arguments) => Check(_methods[method], arguments);

    /// <summary>Checks the arguments a handler was registered with, without the handler.</summary>
    /// <param name="kind">The member of <c>on</c>.</param>
    /// <param name="arguments">The list of arguments.</param>
    /// <returns>What does not fit, or <see langword="null"/> when there is no such trigger.</returns>
    public IReadOnlyList<FieldError>? Trigger(string kind, JsonElement arguments) => _triggers.TryGetValue(kind, out var schema) ? Check(schema, arguments) : null;

    private static FrozenDictionary<string, JsonSchema> Read(JsonElement all) =>
        all.EnumerateObject().ToFrozenDictionary(m => m.Name, m => JsonSchema.FromText(m.Value.GetRawText(), new BuildOptions { SchemaRegistry = new SchemaRegistry() }), StringComparer.Ordinal);

    /// <summary>Checks a value.</summary>
    /// <param name="schema">The schema.</param>
    /// <param name="arguments">The value.</param>
    /// <returns>What does not fit, at most ten places.</returns>
    internal static List<FieldError> Check(JsonSchema schema, JsonElement arguments)
    {
        if (schema.Evaluate(arguments).IsValid)
        {
            return [];
        }

        var found = (schema.Evaluate(arguments, _list).Details ?? [])
            .Where(d => !d.IsValid && d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Keys.Select(keyword => FieldError.Create(d.InstanceLocation.ToString(), CodeOf(keyword))))
            .DistinctBy(e => e.Path)
            .OrderBy(e => e.Path, StringComparer.Ordinal)
            .Take(MaxViolations)
            .ToList();
        return found.Count > 0 ? found : [FieldError.Create(string.Empty, CommonErrorCodes.ValueNotAllowed)];
    }

    private static ErrorCode CodeOf(string keyword) => keyword switch
    {
        "required" or "minItems" => CommonErrorCodes.ValueRequired,
        "minimum" or "maximum" => CommonErrorCodes.ValueOutOfRange,
        "maxLength" or "maxItems" => CommonErrorCodes.ValueTooLong,
        "minLength" => CommonErrorCodes.ValueTooShort,
        "type" or "pattern" => CommonErrorCodes.ValueInvalidFormat,
        _ => CommonErrorCodes.ValueNotAllowed,
    };
}
