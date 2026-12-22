using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Watchpoint.Health.Internal.Bundle;

/// <summary>
/// Makes a configuration export safe for a support bundle (spec HLT §8, HLT-U-026): every secret field (an object with a
/// <c>$secret…</c> member, whether a live reference or the export's <c>$secretRequired</c> marker) and every property named
/// like a secret becomes <c>"***"</c>, so neither secrets nor secret references leave the site.
/// </summary>
internal static partial class ConfigExportSanitizer
{
    /// <summary>Sanitises a configuration bundle in place and returns it.</summary>
    /// <param name="node">The JSON of the export.</param>
    /// <returns>The same node, sanitised.</returns>
    public static JsonNode? Sanitize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj.ToList())
                {
                    if (IsSecretField(value) || SecretName().IsMatch(name))
                    {
                        obj[name] = Redactor.Mask;
                    }
                    else if (name.StartsWith("$secret", StringComparison.Ordinal))
                    {
                        obj.Remove(name);
                    }
                    else
                    {
                        Sanitize(value);
                    }
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (IsSecretField(array[i]))
                    {
                        array[i] = Redactor.Mask;
                    }
                    else
                    {
                        Sanitize(array[i]);
                    }
                }

                break;
        }

        return node;
    }

    private static bool IsSecretField(JsonNode? value) => value is JsonObject o && o.Any(p => p.Key.StartsWith("$secret", StringComparison.Ordinal));

    [GeneratedRegex("(password|secret|token|apikey|authorization|cookie)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();
}
