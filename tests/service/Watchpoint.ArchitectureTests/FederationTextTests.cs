using System.Text.Json;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

/// <summary>What FED says to people has a text in each language: a code that somebody adds to the service is not seen by the tests of the UI.</summary>
public sealed partial class FederationTextTests
{
    [Fact]
    [Trait("spec", "FED")]
    public void FED_U_116_Every_error_and_every_audit_action_has_a_text_in_each_language_and_every_action_is_in_the_catalogue()
    {
        var module = Path.Combine(RepositoryPaths.Root, "src", "service", "Watchpoint.Federation");
        var sources = Directory.EnumerateFiles(module, "*.cs", SearchOption.AllDirectories).Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")).Select(File.ReadAllText).ToList();
        string[] Found(Regex what) => [.. sources.SelectMany(s => what.Matches(s)).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal)];
        var errors = Found(Error());
        var actions = Found(Action());
        errors.Length.ShouldBeGreaterThan(25);
        actions.ShouldContain("federation.linkRevoked");

        var catalogue = File.ReadLines(Path.Combine(RepositoryPaths.Root, "Architecture", "specs", "AUD-audit.md")).Single(l => l.StartsWith("| federation |", StringComparison.Ordinal));
        actions.Where(a => !catalogue.Contains($"`{a["federation.".Length..]}`", StringComparison.Ordinal)).ShouldBeEmpty("AUD §4.1 lists every action");
        foreach (var language in new[] { "en", "fr", "ar" })
        {
            errors.Where(c => !HasText(language, "errors.json", c)).ShouldBeEmpty(language);
            actions.Where(a => !HasText(language, "app.json", "audit.action." + a)).ShouldBeEmpty(language);
        }
    }

    private static bool HasText(string language, string file, string key)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryPaths.Root, "src", "ui", "packages", "i18n", "locales", language, file)));
        var at = document.RootElement;
        return key.Split('.').All(part => at.ValueKind == JsonValueKind.Object && at.TryGetProperty(part, out at)) && at is { ValueKind: JsonValueKind.String } && at.GetString()!.Length > 0;
    }

    [GeneratedRegex("\"(fed(?:\\.[a-z_]+){2,})\"")]
    private static partial Regex Error();

    [GeneratedRegex("\"(federation\\.[a-z]+[A-Z][A-Za-z]+)\"")]
    private static partial Regex Action();
}
