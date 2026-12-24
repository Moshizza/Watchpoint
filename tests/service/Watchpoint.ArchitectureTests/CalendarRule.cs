using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// ARCH-13 (T3.02f): a module that stores the key or id of a calendar reports its uses (<c>ICalendarReferenceProvider</c>, SCH §7). Without it
/// the calendar can be deleted, and what uses it silently stops: alarms are not raised, rights change.
/// </summary>
internal static class CalendarRule
{
    private const string Provider = "ICalendarReferenceProvider";

    /// <summary>The modules with a property (or a positional record parameter) of type <c>string</c> or <c>CalendarId</c> named <c>…Calendar</c>,
    /// <c>…CalendarKey</c> or <c>…CalendarId</c>, and no class that implements the provider.</summary>
    public static IReadOnlyList<string> Violations(IReadOnlyList<ArchAssembly> assemblies, string repositoryRoot)
    {
        var violations = new List<string>();
        foreach (var assembly in assemblies.Where(a => ArchitectureRules.IsModule(a.Name) && a.Name != "Watchpoint.Scheduling"))
        {
            var directory = RepositoryPaths.ServiceProjectDirectory(repositoryRoot, assembly.Name);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            var stored = new List<string>();
            var provides = false;
            foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories).Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj")))
            {
                var text = File.ReadAllText(file);
                if (!text.Contains("Calendar", StringComparison.Ordinal))
                {
                    continue;
                }

                var root = CSharpSyntaxTree.ParseText(text, path: file).GetRoot();
                provides |= root.DescendantNodes().OfType<ClassDeclarationSyntax>().Any(c => c.BaseList?.Types.Any(t => t.Type.ToString().EndsWith(Provider, StringComparison.Ordinal)) == true);
                var named = root.DescendantNodes().OfType<PropertyDeclarationSyntax>().Select(p => (p.Type, p.Identifier))
                    .Concat(root.DescendantNodes().OfType<RecordDeclarationSyntax>().SelectMany(r => r.ParameterList?.Parameters ?? []).Select(p => (Type: p.Type!, p.Identifier)));
                stored.AddRange(named.Where(n => IsCalendar(n.Type, n.Identifier.ValueText))
                    .Select(n => $"{RepositoryPaths.Relative(repositoryRoot, file)}:{n.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {n.Identifier.ValueText}"));
            }

            if (stored.Count > 0 && !provides)
            {
                violations.Add($"{assembly.Name} names a calendar ({stored[0]}) and has no {Provider} (SCH §7): the calendar could be deleted while it is used");
            }
        }

        return violations;
    }

    private static bool IsCalendar(TypeSyntax type, string name) =>
        type.ToString().TrimEnd('?') is "string" or "CalendarId"
        && (name.EndsWith("Calendar", StringComparison.Ordinal) || name.EndsWith("CalendarKey", StringComparison.Ordinal) || name.EndsWith("CalendarId", StringComparison.Ordinal));
}
