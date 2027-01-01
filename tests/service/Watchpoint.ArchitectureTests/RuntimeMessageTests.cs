using System.Text.Json;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

/// <summary>Every message that the runtime of the connections or a shipped connector gives a person has a text (spec IRT §7, INT §4).</summary>
public sealed partial class RuntimeMessageTests
{
    private static readonly string[] _languages = ["en", "fr", "ar"];
    private static readonly string[] _runtime = ["Watchpoint.Integrations", "Watchpoint.Integrations.Hosting", "Watchpoint.Integrations.Loading"];

    [Fact]
    public void IRT_U_196_Every_message_of_the_runtime_has_a_text_in_every_language()
    {
        var all = string.Join('\n', _runtime.Select(p => Sources("src", "service", p)));

        // The dispatcher gives a command with NotGiven to the next owner: nobody sees this one.
        var reasons = Keys(ConnectorMessages(), all).Concat(Keys(ConnectionReasons(), all)).Concat(Keys(Constants(), all))
            .Where(k => k != "cluster.fence.stale_token").Distinct().ToList();
        var upgrades = Keys(UpgradeReasons(), all).Distinct().ToList();
        reasons.ShouldContain("deadlineExceeded");
        reasons.ShouldContain("commandInterrupted");
        reasons.ShouldContain("packageFetching");
        reasons.ShouldContain("notOwned");
        upgrades.ShouldContain("oldVersionHung");

        foreach (var language in _languages)
        {
            using var app = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryPaths.Root, "src", "ui", "packages", "i18n", "locales", language, "app.json")));
            var texts = app.RootElement.GetProperty("config").GetProperty("integrations");
            reasons.Where(k => !texts.GetProperty("reasons").TryGetProperty(k, out _)).ShouldBeEmpty(language);
            upgrades.Where(k => !texts.GetProperty("upgrades").GetProperty("reasons").TryGetProperty(k, out _)).ShouldBeEmpty(language);
        }
    }

    [Fact]
    public void IRT_U_197_Every_message_of_a_shipped_connector_has_a_text_in_every_language()
    {
        var packages = Directory.GetDirectories(Path.Combine(RepositoryPaths.Root, "src", "integrations")).Where(d => File.Exists(Path.Combine(d, "manifest.json"))).ToList();
        packages.Count.ShouldBeGreaterThan(4);
        var missing = new List<string>();
        foreach (var package in packages)
        {
            var keys = Keys(ConnectorMessages(), Sources(package)).Distinct().ToList();
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, "manifest.json")));
            var id = manifest.RootElement.GetProperty("id").GetString()!;
            foreach (var language in _languages)
            {
                using var texts = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, "i18n", language + ".json")));
                missing.AddRange(keys.Where(k => !Has(texts.RootElement, $"packages.{id}.{k}".Split('.'))).Select(k => $"{id} {language} {k}"));
            }
        }

        missing.ShouldBeEmpty();
    }

    private static bool Has(JsonElement element, string[] path)
    {
        foreach (var part in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(part, out element))
            {
                return false;
            }
        }

        return element.ValueKind == JsonValueKind.String;
    }

    private static IEnumerable<string> Keys(Regex pattern, string text) => pattern.Matches(text).Select(m => m.Groups["key"].Value);

    private static string Sources(params string[] path) => string.Join('\n', Directory
        .GetFiles(Path.Combine([RepositoryPaths.Root, .. path]), "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(d => d is "obj" or "bin")).Order(StringComparer.Ordinal).Select(File.ReadAllText));

    [GeneratedRegex("""ConnectorMessage(\.Of)?\(\s*([^()"]*\? )?"(?<key>[^"]+)["]""")]
    private static partial Regex ConnectorMessages();

    [GeneratedRegex("""\"irt\.connection\.(?<key>[a-z]+[A-Z][A-Za-z]*|[a-z]+)["]""")]
    private static partial Regex ConnectionReasons();

    [GeneratedRegex("""(\"irt\.upgrade\.|Reason\(")(?<key>[a-z][A-Za-z]*)["]""")]
    private static partial Regex UpgradeReasons();

    /// <summary>The keys that have a name: of <c>CommandNotDone</c> and of the reasons why a package is not there.</summary>
    [GeneratedRegex("""public const string (NotImported|Interrupted|NotGiven|Fetching|Refused|Platform|Disabled|Missing) = "(?<key>[^"]+)["]""")]
    private static partial Regex Constants();
}
