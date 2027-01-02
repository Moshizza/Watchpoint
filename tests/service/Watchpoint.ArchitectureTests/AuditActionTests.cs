using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using Xunit;

namespace Watchpoint.ArchitectureTests;

/// <summary>The actions of the audit that the spec lists (AUD §4.1), and those that the code writes.</summary>
public sealed partial class AuditActionTests
{
    /// <summary>Listed and not written, with what is in the audit instead (issue #1033). An entry goes when its action is written or no longer listed.</summary>
    private static readonly Dictionary<string, string> _missing = new(StringComparer.Ordinal)
    {
        ["identity.signedOut"] = "nothing",
        ["identity.passwordChanged"] = "nothing",
        ["identity.tokenTheftDetected"] = "nothing",
        ["identity.userDisabled"] = "the change of the configuration",
        ["rights.grantsChanged"] = "the change of the configuration",
        ["rights.groupChanged"] = "the change of the configuration",
        ["rights.escalationDenied"] = "nothing",
        ["secrets.created"] = "secrets.create",
        ["secrets.replaced"] = "secrets.replace",
        ["secrets.deleted"] = "secrets.delete",
        ["secrets.readDenied"] = "secrets.denied",
        ["secrets.readAggregate"] = "secrets.read",
        ["maintenance.autoEnded"] = "maintenance.ended by the system",
        ["integrations.packageInstalled"] = "nothing",
        ["integrations.connectionEnabled"] = "the change of the configuration, when it is made there; nothing for a start by hand",
        ["integrations.connectionDisabled"] = "the change of the configuration, when it is made there; nothing for a stop by hand",
        ["privacy.personalDataViewed"] = "nothing",
        ["privacy.eventsExported"] = "nothing",
    };

    /// <summary>
    /// An action counts as written when a file that has to do with the audit has its name, whole or as module and verb, and not only to compare with it. A name that
    /// such a file uses for something else is taken for the action: this finds what nobody writes, not every mistake.
    /// </summary>
    [Fact]
    public void AUD_U_026_Every_listed_action_is_written_or_is_a_known_gap()
    {
        var spec = File.ReadAllText(Path.Combine(RepositoryPaths.Root, "Architecture", "specs", "AUD-audit.md"));
        var from = spec.IndexOf("### 4.1", StringComparison.Ordinal);
        var listed = Row().Matches(spec[from..spec.IndexOf("\n## ", from, StringComparison.Ordinal)])
            .SelectMany(row => Verb().Matches(WithoutNotes(row.Groups["actions"].Value)).Select(v => row.Groups["module"].Value + "." + v.Groups["verb"].Value)).ToList();
        listed.Count.ShouldBeGreaterThan(70);
        listed.ShouldContain("alarms.muted");

        var files = Directory.EnumerateFiles(Path.Combine(RepositoryPaths.Root, "src", "service"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(File.ReadAllText).Where(text => text.Contains("Audit", StringComparison.Ordinal)).Select(Names).ToList();
        bool Written(string action) => action.IndexOf('.', StringComparison.Ordinal) + 1 is var verb
            && files.Exists(names => names.Contains(action) || (names.Contains(action[..verb]) && names.Contains(action[verb..])));

        listed.Where(a => !Written(a)).Order(StringComparer.Ordinal).ShouldBe(_missing.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>The texts of a file that are not there to compare with.</summary>
    private static HashSet<string> Names(string source) =>
        [.. CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<LiteralExpressionSyntax>()
            .Where(l => l.IsKind(SyntaxKind.StringLiteralExpression) && !l.Ancestors().TakeWhile(a => a is ExpressionSyntax or PatternSyntax)
                .Any(a => a is PatternSyntax || a.IsKind(SyntaxKind.EqualsExpression) || a.IsKind(SyntaxKind.NotEqualsExpression)))
            .Select(l => l.Token.ValueText)];

    /// <summary>What is in brackets explains an action and lists none.</summary>
    private static string WithoutNotes(string actions) => Note().Replace(actions, string.Empty);

    [GeneratedRegex(@"^\| (?<module>[a-z]+) \| (?<actions>.*) \|\s*$", RegexOptions.Multiline)]
    private static partial Regex Row();

    [GeneratedRegex("`(?<verb>[a-z][A-Za-z]+)`")]
    private static partial Regex Verb();

    [GeneratedRegex(@"\([^()]*\)")]
    private static partial Regex Note();
}
