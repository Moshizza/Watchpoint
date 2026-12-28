using System.Text.RegularExpressions;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// ARCH-15 (T9.03): a migration only adds, so that the version before works on the database while a cluster is updated (STO §6.3). What is not used any
/// more is removed one minor version later at the earliest: such a migration is entered here with the version that stopped using it.
/// </summary>
internal static partial class MigrationRule
{
    private static readonly Dictionary<string, string> _allowed = new(StringComparer.Ordinal)
    {
        ["20261120000000_RealignOutboxAndDeviceLinks"] = "before the first release",
    };

    public static IReadOnlyList<string> Violations(string repositoryRoot)
    {
        var violations = new List<string>();
        foreach (var file in Files(repositoryRoot).Where(f => !_allowed.ContainsKey(Path.GetFileNameWithoutExtension(f))))
        {
            var text = File.ReadAllText(file);
            var down = text.IndexOf("void Down(", StringComparison.Ordinal);
            var up = down < 0 ? text : text[..down];
            violations.AddRange(Removes().Matches(up).Select(m => $"{RepositoryPaths.Relative(repositoryRoot, file)}: {m.Value.Trim()}"));
            violations.AddRange(AddsColumn().Matches(up)
                .Where(m => m.Value.Contains("nullable: false", StringComparison.Ordinal) && !m.Value.Contains("defaultValue", StringComparison.Ordinal))
                .Select(m => $"{RepositoryPaths.Relative(repositoryRoot, file)}: a required column without a default, which the version before does not write"));
        }

        return violations;
    }

    internal static IEnumerable<string> Files(string repositoryRoot) =>
        Directory.EnumerateDirectories(Path.Combine(repositoryRoot, "src", "service"), "Migrations", SearchOption.AllDirectories)
            .Where(d => !d.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs"));

    // By name and in SQL. Without an index or a constraint the version before still works.
    [GeneratedRegex(@"\.(DropTable|DropColumn|DropSchema|DropSequence|Rename\w+|AlterColumn)\b|\bDROP\s+(TABLE|COLUMN|SCHEMA|VIEW|FUNCTION|SEQUENCE|TYPE)\b|\bRENAME\s+(TO|COLUMN)\b|\bALTER\s+COLUMN\b|\bTRUNCATE\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex Removes();

    [GeneratedRegex(@"\.AddColumn<[^;]*;")]
    private static partial Regex AddsColumn();
}
