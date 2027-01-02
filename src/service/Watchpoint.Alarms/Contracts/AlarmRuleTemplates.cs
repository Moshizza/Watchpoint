using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Alarms.Internal.Lifecycle;

namespace Watchpoint.Alarms.Contracts;

/// <summary>
/// Reads the documents of alarm rule templates (<c>rules/*.json</c>, spec ALM §4.4): an <see cref="AlarmRule"/> without id that names only what differs from a
/// new rule. The standard library and the packages have the same format.
/// </summary>
public static class AlarmRuleTemplates
{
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

    /// <summary>Reads a template.</summary>
    /// <param name="json">The document.</param>
    /// <returns>The template, with an empty id.</returns>
    /// <exception cref="JsonException">It is not a rule template, or has a member that a rule does not have.</exception>
    public static AlarmRule Parse(string json)
    {
        // The members are laid over the document of a rule with every default, so a member the template leaves out keeps its default (the document
        // deserializer sets an absent member to null). The id is required and a template has none.
        var template = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("A rule template is a JSON object.");
        var document = JsonSerializer.SerializeToNode(_defaults, AlarmJson.Info<AlarmRule>())!.AsObject();
        foreach (var (name, value) in template)
        {
            document[name] = value?.DeepClone();
        }

        try
        {
            var rule = document.Deserialize(AlarmJson.StrictInfo<AlarmRule>()) ?? throw new JsonException("A rule template is a JSON object.");
            return rule with { Id = default };
        }
        catch (NotSupportedException ex)
        {
            // What a trigger or an end without its "type" ends in.
            throw new JsonException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Why a template of a package cannot be used. Its expressions and events are checked when its rule is made: they need the types of the site.
    /// </summary>
    /// <param name="json">The document.</param>
    /// <returns>The reason, or <see langword="null"/>.</returns>
    public static string? WhyUnusableInPackage(string json)
    {
        try
        {
            return Parse(json).Scope is { System: false, Types.Count: > 0 } ? null : "scope.types names the device types of a template of a package";
        }
        catch (JsonException ex)
        {
            return ex.Message;
        }
    }
}
