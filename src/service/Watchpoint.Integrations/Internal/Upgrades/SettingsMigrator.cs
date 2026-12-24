using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents;

namespace Watchpoint.Integrations.Internal.Upgrades;

/// <summary>
/// Turns the settings of one package version into those of another with the target's migrations (IRT §11). Settings only:
/// secrets are not in them, so a migration cannot reach a secret, and a refusal names the operation, never a value.
/// </summary>
internal static class SettingsMigrator
{
    /// <summary>The most a patched document may hold: <c>copy</c> could otherwise double it with every operation.</summary>
    private const int MaxBytes = 256 * 1024;

    public static Result<JsonElement> Migrate(IReadOnlyList<SettingsMigrationDoc> migrations, JsonElement settings, SemVersion from, SemVersion to)
    {
        var root = JsonNode.Parse(settings.GetRawText())!;
        var version = from;
        // Each migration that applies moves the settings on, so the next one sees where they are now. Going back applies none.
        foreach (var migration in migrations.Where(m => m.To <= to))
        {
            if (version >= migration.To || !migration.From.Satisfies(version))
            {
                continue;
            }

            for (var i = 0; i < migration.Patch.Count; i++)
            {
                var operation = migration.Patch[i];
                if (!TryApply(root, operation) || Encoding.UTF8.GetByteCount(root.ToJsonString()) > MaxBytes)
                {
                    return Error.Create(ErrorKind.Unprocessable, IntegrationErrors.UpgradeMigrationFailed,
                        ("to", migration.To.ToString()), ("operation", i.ToString(CultureInfo.InvariantCulture)), ("op", operation.Op));
                }
            }

            version = migration.To;
        }

        return JsonSerializer.SerializeToElement(root);
    }

    private static bool TryApply(JsonNode root, SettingsPatchDoc operation)
    {
        var value = operation.Value is { } given ? JsonNode.Parse(given.GetRawText()) : null;
        switch (operation.Op)
        {
            case "add":
                return TryAdd(root, operation.Path, value);
            case "remove":
                return TryRemove(root, operation.Path, out _);
            case "replace":
                return TryRemove(root, operation.Path, out _) && TryAdd(root, operation.Path, value);
            case "move":
                return TryRemove(root, operation.From!, out var moved) && TryAdd(root, operation.Path, moved);
            case "copy":
                return TryGet(root, operation.From!, out var copied) && TryAdd(root, operation.Path, copied?.DeepClone());
            case "test":
                return TryGet(root, operation.Path, out var found) && JsonNode.DeepEquals(found, value);
            default:
                return false;
        }
    }

    private static bool TryGet(JsonNode root, string pointer, out JsonNode? value)
    {
        value = root;
        foreach (var token in pointer.Split('/').Skip(1).Select(Unescape))
        {
            switch (value)
            {
                case JsonObject obj when obj.TryGetPropertyValue(token, out var child):
                    value = child;
                    break;
                case JsonArray array when Index(token) is { } index && index < array.Count:
                    value = array[index];
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static bool TryParent(JsonNode root, string pointer, out JsonNode? parent, out string last)
    {
        var slash = pointer.LastIndexOf('/');
        last = Unescape(pointer[(slash + 1)..]);
        return TryGet(root, pointer[..slash], out parent);
    }

    private static bool TryAdd(JsonNode root, string pointer, JsonNode? value)
    {
        if (!TryParent(root, pointer, out var parent, out var last))
        {
            return false;
        }

        switch (parent)
        {
            case JsonObject obj:
                obj[last] = value;
                return true;
            case JsonArray array when (last == "-" ? array.Count : Index(last)) is { } index && index <= array.Count:
                array.Insert(index, value);
                return true;
            default:
                return false;
        }
    }

    private static bool TryRemove(JsonNode root, string pointer, out JsonNode? removed)
    {
        removed = null;
        if (!TryParent(root, pointer, out var parent, out var last))
        {
            return false;
        }

        switch (parent)
        {
            case JsonObject obj when obj.TryGetPropertyValue(last, out removed):
                return obj.Remove(last);
            case JsonArray array when Index(last) is { } index && index < array.Count:
                removed = array[index];
                array.RemoveAt(index);
                return true;
            default:
                return false;
        }
    }

    /// <summary>An array index as RFC 6901 writes it: digits without a leading zero.</summary>
    private static int? Index(string token) =>
        (token.Length == 1 || !token.StartsWith('0')) && int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : null;

    private static string Unescape(string token) => token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
}
