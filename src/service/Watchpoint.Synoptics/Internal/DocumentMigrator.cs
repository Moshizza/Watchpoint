using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Results;
using Watchpoint.Synoptics.Contracts;

namespace Watchpoint.Synoptics.Internal;

/// <summary>
/// Brings a document to the current schema version (spec SYN §6), step by step. Pure: the given document is never changed, so
/// what is stored stays as it was until it is published again. Step <c>i</c> turns version <c>i + 1</c> into <c>i + 2</c>; the
/// client implements the same steps, tested with the vectors of <c>tests/vectors/synoptics</c>.
/// </summary>
internal sealed class DocumentMigrator(IReadOnlyList<Action<JsonObject>>? steps = null)
{
    public const string VersionProperty = "schemaVersion";

    private readonly IReadOnlyList<Action<JsonObject>> _steps = steps ?? [];

    public int CurrentVersion => _steps.Count + 1;

    /// <summary>The version a document states; 0 when it states none that can be read.</summary>
    public static int VersionOf(JsonElement document) =>
        document.ValueKind == JsonValueKind.Object && document.TryGetProperty(VersionProperty, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var version) && version > 0 ? version : 0;

    public Result<JsonElement> Migrate(JsonElement document)
    {
        var version = VersionOf(document);
        if (version > CurrentVersion)
        {
            return Error.Create(ErrorKind.Validation, SynopticErrors.VersionUnsupported, ("version", version), ("max", CurrentVersion));
        }

        // A document that states no version is left as it is: the schema refuses it.
        if (version == 0 || version == CurrentVersion)
        {
            return document;
        }

        var node = JsonNode.Parse(document.GetRawText())!.AsObject();
        for (var i = version - 1; i < _steps.Count; i++)
        {
            _steps[i](node);
            node[VersionProperty] = i + 2;
        }

        return JsonSerializer.SerializeToElement(node);
    }
}
