using System.Text.RegularExpressions;

namespace Watchpoint.ArchitectureTests;

/// <summary>What ARCH-9…ARCH-11 (TST §6, T0.17) know about one module, read from its spec.</summary>
internal sealed partial record ModuleSpec(
    string SpecFile,
    IReadOnlySet<string> ErrorCodes,
    (int Min, int Max)? EventIdRange,
    IReadOnlySet<int> ObservabilityEventIds)
{
    /// <summary>
    /// Whether the spec enumerates individual event ids at all (a table, possibly with range rows) rather than only
    /// describing its whole range in prose (e.g. SCH §8): only then is "not listed" meaningful on its own.
    /// </summary>
    public bool HasDiscreteObservabilityTable => ObservabilityEventIds.Count > 0;

    /// <summary>Reads every <c>Architecture/specs/*.md</c> file and maps each assembly its header lists to its data.</summary>
    public static IReadOnlyDictionary<string, ModuleSpec> LoadAll(string repositoryRoot)
    {
        var map = new Dictionary<string, ModuleSpec>(StringComparer.Ordinal);
        var specsDir = Path.Combine(repositoryRoot, "Architecture", "specs");
        foreach (var file in Directory.EnumerateFiles(specsDir, "*.md"))
        {
            var text = File.ReadAllText(file);
            var assemblies = ProjectPath().Matches(text).Select(m => m.Groups["assembly"].Value).Distinct(StringComparer.Ordinal).ToList();
            if (assemblies.Count == 0)
            {
                continue;
            }

            var errorsSection = SpecText.Section(text, "errors");
            var observabilitySection = SpecText.Section(text, "observability");
            var spec = new ModuleSpec(
                Path.GetFileName(file),
                SpecText.ExpandCodes(errorsSection),
                SpecText.EventIdRange(text),
                SpecText.ObservabilityEventIds(observabilitySection.Length > 0 ? observabilitySection : errorsSection));
            foreach (var assembly in assemblies)
            {
                map[$"Watchpoint.{assembly}"] = spec;
            }
        }

        return map;
    }

    /// <summary>
    /// The error codes documented anywhere in <c>Architecture/specs/*.md</c>, union of every module's own set: a module
    /// implementing another module's contract (e.g. Rights' <c>ICommandAuthorizer</c> adapter) legitimately returns that
    /// other module's own codes "as they are" (CMD §13), so ARCH-9 is not scoped to the emitting module's own spec alone.
    /// </summary>
    public static IReadOnlySet<string> AllErrorCodes(IReadOnlyDictionary<string, ModuleSpec> specs) =>
        specs.Values.SelectMany(s => s.ErrorCodes).ToHashSet(StringComparer.Ordinal);

    /// <summary>The error codes of Kernel's own common catalogue (K §5.5), allowed in every module without redocumenting them.</summary>
    public static IReadOnlySet<string> CommonErrorCodes(string repositoryRoot) =>
        SourceLiterals.ScanLiterals(Path.Combine(repositoryRoot, "src", "service", "Watchpoint.Kernel"), LiteralTargets.ErrorCodeTargets)
            .Select(l => l.Value)
            .Where(v => v is not null)
            .ToHashSet(StringComparer.Ordinal)!;

    [GeneratedRegex(@"`src/service/Watchpoint\.(?<assembly>[A-Za-z.]+)`")]
    private static partial Regex ProjectPath();
}
