using System.Text.Json.Nodes;

namespace Watchpoint.Health.Internal.Bundle;

/// <summary>
/// Makes a configuration export safe for a support bundle (spec HLT §8, HLT-U-026): every secret field (an object with a
/// <c>$secret…</c> member, whether a live reference or the export's <c>$secretRequired</c> marker) and every property named
/// like a secret (<see cref="SecretNames"/>) becomes <c>"***"</c>, and secrets inside other strings (connection strings,
/// private keys, URL credentials) are masked, so neither secrets nor secret references leave the site.
/// </summary>
internal static class ConfigExportSanitizer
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
                    if (IsSecretField(value) || SecretNames.IsSecret(name))
                    {
                        obj[name] = Redactor.Mask;
                    }
                    else if (name.StartsWith("$secret", StringComparison.Ordinal))
                    {
                        obj.Remove(name);
                    }
                    else if (value is JsonValue text && text.TryGetValue<string>(out var s))
                    {
                        obj[name] = Redactor.MaskSecrets(s);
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
                    else if (array[i] is JsonValue text && text.TryGetValue<string>(out var s))
                    {
                        array[i] = Redactor.MaskSecrets(s);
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
}
