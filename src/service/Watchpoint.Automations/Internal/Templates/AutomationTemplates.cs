using System.Text.Json;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Automations.Internal.Templates;

/// <summary>
/// The templates of the gallery (spec AUT §9.1): automations with gaps, embedded in this assembly. The editor asks for what is missing, and what comes
/// out is an ordinary automation in the draft: nothing here is ever run, and a template gives nobody a right.
/// </summary>
internal static class AutomationTemplates
{
    private const string Prefix = "templates/";

    private static readonly Lazy<IReadOnlyList<AutomationTemplate>> _all = new(Load);

    /// <summary>Gets the templates in the order they are shown.</summary>
    public static IReadOnlyList<AutomationTemplate> All => _all.Value;

    private static List<AutomationTemplate> Load()
    {
        var assembly = typeof(AutomationTemplates).Assembly;
        List<AutomationTemplate> templates = [];
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            templates.Add(JsonSerializer.Deserialize<AutomationTemplate>(stream, JsonSerializerOptions.Web) ?? throw new JsonException($"{name} is empty."));
        }

        return templates;
    }
}

/// <summary>An automation with gaps.</summary>
/// <param name="Key">Its key, and how the key of the automation begins.</param>
/// <param name="Name">Its name, and the name of the automation until somebody gives another one.</param>
/// <param name="Description">What it does.</param>
/// <param name="Notes">What somebody has to know before they use it.</param>
/// <param name="Asks">What is asked, in this order. The name and the script user are asked for each template.</param>
/// <param name="Document">
/// The document. A text <c>${name}</c> stands for the answer as it is, and within a longer text for its characters; <c>{ "$text": … }</c> is a text in the language of
/// whoever makes the automation; <c>{ "$kinds": { of, conditions } }</c> is the condition for the capability the chosen devices have, and for several kinds of devices each condition
/// behind <c>has(device.capability)</c>: a condition for a capability no chosen device has would be refused. An object with <c>$if</c> is there only when that question was answered,
/// and not with no. <c>${identity}</c> is the script user.
/// </param>
internal sealed record AutomationTemplate(string Key, LocalizedName Name, LocalizedName Description, IReadOnlyList<LocalizedName> Notes, IReadOnlyList<TemplateAsk> Asks, JsonElement Document);

/// <summary>One thing a template asks for.</summary>
/// <param name="Name">How the document names it.</param>
/// <param name="Kind"><c>location</c>, <c>devices</c>, <c>people</c> (who gets a message), <c>audience</c> (who is asked), <c>timeOfDay</c>, <c>duration</c>, <c>number</c> or <c>yesNo</c>.</param>
/// <param name="Label">What it is.</param>
/// <param name="Hint">What follows from the answer.</param>
/// <param name="Optional">Whether it can stay empty; its member of the document is then left out.</param>
/// <param name="Capabilities">Of <c>devices</c>: one of these the type needs.</param>
/// <param name="Default">The answer that is there at the start. What has none has to be answered.</param>
/// <param name="Min">The least one.</param>
/// <param name="Max">The greatest one.</param>
/// <param name="When">Asked only when this other question was answered, and not with no; then it has to be answered.</param>
internal sealed record TemplateAsk(string Name, string Kind, LocalizedName Label, LocalizedName? Hint = null, bool Optional = false, IReadOnlyList<string>? Capabilities = null, string? Default = null,
    JsonElement? Min = null, JsonElement? Max = null, string? When = null);
