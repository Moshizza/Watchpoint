using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>
/// The rule templates of the standard library (spec ALM §4.4): the documents of <c>types/rules/*.json</c>, embedded in this assembly. A document is
/// an <see cref="AlarmRule"/> without id; its <see cref="AlarmRule.Key"/> is the template key.
/// </summary>
internal sealed class StandardRuleTemplates : IAlarmRuleTemplateSource
{
    private const string Prefix = "rules/";

    private static readonly AlarmRule _defaults = new()
    {
        Id = Watchpoint.Kernel.Ids.AlarmRuleId.From(Guid.Parse("00000000-0000-7000-8000-000000000001")),
        Key = "template",
        Name = Watchpoint.Kernel.Text.LocalizedName.Of("template"),
        Scope = new RuleScope(System: true),
        Trigger = new RuleTrigger.OnState("true"),
        Priority = 500,
        Lifecycle = new LifecyclePolicy(),
    };

    private static readonly Lazy<AlarmRule[]> _templates = new(Load);

    /// <inheritdoc />
    public IReadOnlyList<AlarmRule> Templates => _templates.Value;

    /// <summary>Reads a template document.</summary>
    /// <param name="json">The document.</param>
    /// <returns>The template, with an empty id.</returns>
    public static AlarmRule Parse(string json)
    {
        // A template names only what differs from a new rule: its members are laid over the document of a rule with every default, so a member
        // it leaves out keeps its default (the document deserializer sets an absent member to null). The id is required and a template has none.
        var template = JsonNode.Parse(json)?.AsObject() ?? throw new JsonException("A rule template is a JSON object.");
        var document = JsonSerializer.SerializeToNode(_defaults, AlarmJson.Info<AlarmRule>())!.AsObject();
        foreach (var (name, value) in template)
        {
            document[name] = value?.DeepClone();
        }

        var rule = document.Deserialize(AlarmJson.Info<AlarmRule>()) ?? throw new JsonException("A rule template is a JSON object.");
        return rule with { Id = default };
    }

    private static AlarmRule[] Load()
    {
        var assembly = typeof(StandardRuleTemplates).Assembly;
        var templates = new List<AlarmRule>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            templates.Add(Parse(reader.ReadToEnd()));
        }

        return [.. templates];
    }
}
