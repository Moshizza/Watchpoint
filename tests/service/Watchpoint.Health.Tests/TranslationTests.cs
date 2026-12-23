using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Capacity;
using Watchpoint.Health.Internal.Thresholds;
using Xunit;

namespace Watchpoint.Health.Tests;

/// <summary>HLT-U-030: every text the health module emits is translated in en, fr and ar.</summary>
public sealed partial class TranslationTests
{
    private static readonly string[] _cultures = ["en", "fr", "ar"];

    [Fact]
    public void HLT_U_030_labels_messages_recommendations_and_metrics_are_translated_in_every_culture()
    {
        var root = RepositoryRoot();
        var keys = EmittedKeys(Path.Combine(root, "src", "service", "Watchpoint.Health")).ToList();

        // The scan must see the collectors' and the advisor's texts, not an empty folder.
        Assert.Contains("health.items.cpu", keys);
        Assert.Contains("health.messages.databaseUnreachable", keys);
        Assert.Contains("health.recommendations.storage.extend", keys);
        Assert.Contains("health.metrics.node.cpu", keys);

        foreach (var culture in _cultures)
        {
            var bundle = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "src", "ui", "packages", "i18n", "locales", culture, "app.json")))!;
            var missing = keys.Where(key => Lookup(bundle, key) is null).ToList();
            Assert.True(missing.Count == 0, $"{culture}: missing {string.Join(", ", missing)}");
        }
    }

    [Fact]
    public void HLT_U_030_translations_take_the_same_arguments_in_every_culture()
    {
        var root = RepositoryRoot();
        var bundles = _cultures.ToDictionary(c => c,
            c => JsonNode.Parse(File.ReadAllText(Path.Combine(root, "src", "ui", "packages", "i18n", "locales", c, "app.json")))!["health"]!);
        foreach (var (key, english) in Leaves(bundles["en"], "health"))
        {
            var expected = Arguments(english);
            foreach (var culture in _cultures.Skip(1))
            {
                var text = Lookup(bundles[culture], key["health.".Length..]);
                Assert.NotNull(text);
                Assert.True(expected.SetEquals(Arguments(text)), $"{culture} {key}: arguments differ from en");
            }
        }
    }

    /// <summary>The keys the module can emit: item labels, messages, recommendations, categories, statuses and metric names.</summary>
    private static IEnumerable<string> EmittedKeys(string source)
    {
        var code = string.Join('\n', Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(File.ReadAllText));
        foreach (Match match in TextCall().Matches(code))
        {
            var group = match.Groups["kind"].Value switch
            {
                "Item" => "items",
                "Says" => "messages",
                _ => "recommendations",
            };
            yield return $"health.{group}.{match.Groups["key"].Value}";
        }

        foreach (var rule in Constants(typeof(CapacityRules)))
        {
            yield return $"health.recommendations.{rule}";
        }

        foreach (var metric in Constants(typeof(HealthMetrics)).Concat(EvidenceCall().Matches(code).Select(m => m.Groups["name"].Value)))
        {
            yield return $"health.metrics.{metric}";
        }

        foreach (var category in Constants(typeof(HealthCategories)))
        {
            yield return $"health.categories.{category}";
        }

        foreach (var status in Enum.GetNames<HealthStatus>())
        {
            yield return $"health.status.{char.ToLowerInvariant(status[0])}{status[1..]}";
        }
    }

    private static IEnumerable<string> Constants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);

    private static string? Lookup(JsonNode node, string key)
    {
        JsonNode? current = node;
        foreach (var part in key.Split('.'))
        {
            current = current is JsonObject o && o.TryGetPropertyValue(part, out var next) ? next : null;
        }

        return current is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private static IEnumerable<(string Key, string Text)> Leaves(JsonNode node, string prefix) =>
        node switch
        {
            JsonObject o => o.SelectMany(p => Leaves(p.Value!, $"{prefix}.{p.Key}")),
            JsonValue v => [(prefix, v.GetValue<string>())],
            _ => [],
        };

    /// <summary>The ICU arguments of a text: a brace opened at a text level (even depth) starts one; select branches are text.</summary>
    private static HashSet<string> Arguments(string text)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{')
            {
                if (depth % 2 == 0)
                {
                    names.Add(Argument().Match(text, i + 1).Groups["name"].Value);
                }

                depth++;
            }
            else if (text[i] == '}')
            {
                depth--;
            }
        }

        return names;
    }

    [GeneratedRegex("""Texts\.(?<kind>Item|Says|Recommend)\("(?<key>[A-Za-z.]+)"\s*[,)]""")]
    private static partial Regex TextCall();

    [GeneratedRegex("""Evidence\("(?<name>[A-Za-z0-9.]+)"\s*,""")]
    private static partial Regex EvidenceCall();

    [GeneratedRegex("""\G\s*(?<name>[A-Za-z]+)""")]
    private static partial Regex Argument();

    private static string RepositoryRoot()
    {
        // From the test output folder (CallerFilePath is path-mapped in CI builds).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
