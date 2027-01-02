using Watchpoint.Alarms.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>
/// The rule templates of the standard library (spec ALM §4.4): the documents of <c>types/rules/*.json</c>, embedded in this assembly. A document is
/// an <see cref="AlarmRule"/> without id; its <see cref="AlarmRule.Key"/> is the template key.
/// </summary>
internal sealed class StandardRuleTemplates : IAlarmRuleTemplateSource
{
    private const string Prefix = "rules/";

    private static readonly Lazy<AlarmRule[]> _templates = new(Load);

    /// <inheritdoc />
    public IReadOnlyList<AlarmRule> Templates => _templates.Value;

    private static AlarmRule[] Load()
    {
        var assembly = typeof(StandardRuleTemplates).Assembly;
        var templates = new List<AlarmRule>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            templates.Add(AlarmRuleTemplates.Parse(reader.ReadToEnd()));
        }

        return [.. templates];
    }
}
