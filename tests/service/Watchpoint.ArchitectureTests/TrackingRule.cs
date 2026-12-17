using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// ARCH-12 (T0.21): a test double of the database must not track changes when production does not. Production contexts
/// default to <c>QueryTrackingBehavior.NoTracking</c> (STO §3); a SQLite harness that tracks hides an entity loaded and
/// edited in place without <c>AsTracking()</c>, which saves nothing on PostgreSQL while its unit test passes.
/// </summary>
internal static class TrackingRule
{
    private const string NoTracking = "QueryTrackingBehavior.NoTracking";
    private static readonly string[] _roots = ["src", "tests"];

    /// <summary>Every statement that calls <c>UseSqlite(…)</c> under <c>src/</c> or <c>tests/</c> also sets
    /// <c>UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)</c>.</summary>
    public static IReadOnlyList<string> Violations(string repositoryRoot)
    {
        var violations = new List<string>();
        foreach (var file in _roots.Select(d => Path.Combine(repositoryRoot, d)).Where(Directory.Exists).SelectMany(SourceFiles))
        {
            var text = File.ReadAllText(file);
            if (!text.Contains("UseSqlite", StringComparison.Ordinal))
            {
                continue;
            }

            var root = CSharpSyntaxTree.ParseText(text, path: file).GetRoot();
            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(i => Name(i) == "UseSqlite"))
            {
                var statement = call.FirstAncestorOrSelf<StatementSyntax>() as SyntaxNode
                    ?? call.FirstAncestorOrSelf<ArrowExpressionClauseSyntax>() as SyntaxNode ?? call;
                var setsNoTracking = statement.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Any(i => Name(i) == "UseQueryTrackingBehavior" && i.ArgumentList.Arguments.ToString().EndsWith(NoTracking, StringComparison.Ordinal));
                if (!setsNoTracking)
                {
                    var line = call.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    violations.Add($"{RepositoryPaths.Relative(repositoryRoot, file)}:{line} calls UseSqlite without " +
                        $"UseQueryTrackingBehavior({NoTracking}) in the same statement (production does not track, STO §3)");
                }
            }
        }

        return violations;
    }

    private static string? Name(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        _ => null,
    };

    private static IEnumerable<string> SourceFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "node_modules"));
}
