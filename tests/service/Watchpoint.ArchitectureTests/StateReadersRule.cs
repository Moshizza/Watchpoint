using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// ARCH-16 (#983): a value of a property can hold personal data, and every way out of the node follows the right to see it (MOD §4.6). So each class
/// that reads the live state or the records of properties is listed here with what it does about it, and a new one fails until it is.
/// </summary>
internal static class StateReadersRule
{
    private static readonly HashSet<string> _sources = new(StringComparer.Ordinal) { "IStateReader", "IPartitionStates", "IStateChangeFeed", "PropertyRecordBody" };

    /// <summary>The store and the pipeline themselves: values go in there, and come out through the types above.</summary>
    private static readonly string[] _inside = ["Watchpoint.State/Internal/", "Watchpoint.State/StateModule.cs", "Watchpoint.Pipeline/"];

    private static readonly Dictionary<string, string> _known = new(StringComparer.Ordinal)
    {
        ["Watchpoint.Alarms: AlarmSubscriber"] = "compares in conditions; the texts of an alarm take the payload of an event without its personal fields",
        ["Watchpoint.Alarms: StateDeviceSource"] = "compares in conditions; SeenBy hides personal data where somebody sees the result",
        ["Watchpoint.Automations: AutomationSubscriber"] = "PersonalValues: not known to an identity without the right",
        ["Watchpoint.Automations: TriggerDevice"] = "PersonalValues: not known to an identity without the right",
        ["Watchpoint.Commands: CommandProcessor"] = "what was observed goes into the record through ICommandStateView.ToRecord",
        ["Watchpoint.Commands: CommandsModule"] = "only makes the reader below",
        ["Watchpoint.Commands: StateReaderView"] = "ToRecord removes personal data",
        ["Watchpoint.Events: HealthEventDeriver"] = "reads the connectivity, no property",
        ["Watchpoint.Events: StateServerAvailability"] = "reads the connectivity, no property",
        ["Watchpoint.History: PropertyWriter"] = "stores the value without personal data",
        ["Watchpoint.Scripting: DevicesArea"] = "removes what the identity of the script may not see of the device",
        ["Watchpoint.Scripting: TriggerMatcher"] = "removes what the identity of the script may not see; a change of that alone starts nothing",
        ["Watchpoint.Scripting: VirtualArea"] = "reads the connectivity, no property",
        ["Watchpoint.State: AggregatesTopic"] = "sends numbers",
        ["Watchpoint.State: DevicesTopic"] = "masks for each reader",
        ["Watchpoint.State: StateEndpoints"] = "masks for the reader",
        ["Watchpoint.State: VisibleAggregates"] = "counts",
    };

    public static IReadOnlyList<string> Violations(string repositoryRoot)
    {
        var found = Readers(repositoryRoot);
        return
        [
            .. found.Where(r => !_known.ContainsKey(r)).Select(r => $"{r} reads values of properties; say in StateReadersRule and MOD §4.6 what it does with personal data"),
        ];
    }

    /// <summary>The entries of the list that no longer read anything.</summary>
    public static IReadOnlyList<string> Stale(string repositoryRoot) => [.. _known.Keys.Except(Readers(repositoryRoot))];

    private static List<string> Readers(string repositoryRoot)
    {
        var service = Path.Combine(repositoryRoot, "src", "service");
        var readers = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(service, "*.cs", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(service, file).Replace('\\', '/');
            if (path.Split('/').Any(p => p is "bin" or "obj") || _inside.Any(i => path.StartsWith(i, StringComparison.Ordinal)))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (!_sources.Any(s => text.Contains(s, StringComparison.Ordinal)))
            {
                continue;
            }

            // Names in the code only: a comment that mentions one reads nothing, and a declaration is no use.
            var uses = CSharpSyntaxTree.ParseText(text, path: file).GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>().Where(n => _sources.Contains(n.Identifier.ValueText));
            readers.UnionWith(uses.Select(u => u.Ancestors().OfType<BaseTypeDeclarationSyntax>().LastOrDefault()).Where(t => t is not null)
                .Select(t => $"{path.Split('/')[0]}: {t!.Identifier.ValueText}"));
        }

        return [.. readers];
    }
}
