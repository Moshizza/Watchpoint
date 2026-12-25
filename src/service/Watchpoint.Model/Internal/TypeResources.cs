using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Model.Internal;

/// <summary>
/// Provides translations and symbols (spec MOD §4.5).
/// </summary>
internal sealed class TypeResources : ITypeResources
{
    private readonly IReadOnlyDictionary<string, ReadOnlyMemory<byte>> _symbols;
    private readonly IReadOnlyDictionary<string, byte[]> _translationBundles;
    private readonly IReadOnlyDictionary<string, string> _etags;

    public TypeResources(
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> symbols,
        IReadOnlyDictionary<string, byte[]> translationBundles,
        IReadOnlyDictionary<string, string> etags)
    {
        _symbols = symbols;
        _translationBundles = translationBundles;
        _etags = etags;
    }

    public IReadOnlyList<string> ListSymbols() =>
        [.. _symbols.Keys.Where(k => k.Contains('/', StringComparison.Ordinal)).Select(k => k[..k.LastIndexOf('/')]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public ReadOnlyMemory<byte> GetTranslationBundle(string culture, out string etag)
    {
        if (_translationBundles.TryGetValue(culture, out var bytes) && _etags.TryGetValue(culture, out var tag))
        {
            etag = tag;
            return bytes;
        }

        etag = "\"empty\"";
        return "{}"u8.ToArray();
    }

    public Result<ReadOnlyMemory<byte>> GetSymbol(string symbolId, OverallState state)
    {
        var stateStr = state.ToString();
        var camelState = char.ToLowerInvariant(stateStr[0]) + stateStr[1..];

        if (_symbols.TryGetValue($"{symbolId}/{camelState}.svg", out var exactSvg))
        {
            return exactSvg;
        }

        if (_symbols.TryGetValue($"{symbolId}/default.svg", out var defaultSvg))
        {
            return defaultSvg;
        }

        return Error.NotFound(ModelErrors.SymbolNotFound.Value, ("symbolId", symbolId), ("state", camelState));
    }

    public static TypeResources Build(
        IReadOnlyDictionary<string, JsonElement> standardBundles,
        IReadOnlyDictionary<string, IReadOnlyList<JsonDocument>> packageBundles,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> symbols)
    {
        var allCultures = standardBundles.Keys.Concat(packageBundles.Keys).Distinct(StringComparer.Ordinal);
        var bundles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var etags = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var culture in allCultures)
        {
            // Deep merge: a package bundle shares top-level keys (`types`, `capabilities`) with the standard
            // library, so writing its properties side by side would give duplicate keys and JSON readers keep
            // only the last one, dropping every standard translation.
            var merged = new JsonObject();
            if (standardBundles.TryGetValue(culture, out var stdElem) && stdElem.ValueKind == JsonValueKind.Object)
            {
                MergeInto(merged, JsonObject.Create(stdElem)!);
            }

            if (packageBundles.TryGetValue(culture, out var pkgList))
            {
                foreach (var pkgDoc in pkgList)
                {
                    if (pkgDoc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        MergeInto(merged, JsonObject.Create(pkgDoc.RootElement)!);
                    }
                }
            }

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
            {
                merged.WriteTo(writer);
            }

            var bytes = stream.ToArray();
            bundles[culture] = bytes;

            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            etags[culture] = $"\"{hash}\"";
        }

        return new TypeResources(symbols, bundles, etags);
    }

    private static void MergeInto(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source)
        {
            if (value is JsonObject sourceChild && target[key] is JsonObject targetChild)
            {
                MergeInto(targetChild, sourceChild);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }
}
