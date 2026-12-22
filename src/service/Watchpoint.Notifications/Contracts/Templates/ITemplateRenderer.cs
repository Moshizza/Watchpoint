using System.Text.Json;

namespace Watchpoint.Notifications.Contracts.Templates;

/// <summary>Who a template is rendered for: culture and time zone of the recipient.</summary>
/// <param name="Culture">The culture, e.g. <c>fr</c>.</param>
/// <param name="TimeZone">The IANA time zone, e.g. <c>Europe/Paris</c>.</param>
public sealed record RenderTarget(string Culture, string TimeZone);

/// <summary>A rendered template.</summary>
/// <param name="Subject">The subject.</param>
/// <param name="Body">The body.</param>
/// <param name="MissingValues">The placeholders that had no value (rendered empty).</param>
public sealed record RenderedTemplate(string? Subject, string Body, IReadOnlyList<string> MissingValues);

/// <summary>A template problem found at save time.</summary>
/// <param name="Placeholder">The placeholder or section.</param>
/// <param name="Line">The 1-based line.</param>
/// <param name="Reason"><c>unknown</c>, <c>unclosed</c>, <c>unexpected_close</c>, <c>filter</c>, <c>syntax</c>.</param>
public sealed record TemplateProblem(string Placeholder, int Line, string Reason);

/// <summary>Renders templates with the mustache-like placeholder engine (spec NOT §6.2); no code execution.</summary>
public interface ITemplateRenderer
{
    /// <summary>Renders a template.</summary>
    /// <param name="definition">The template.</param>
    /// <param name="model">The placeholder data.</param>
    /// <param name="target">The recipient's culture and time zone.</param>
    /// <returns>The rendered subject and body.</returns>
    RenderedTemplate Render(NotificationTemplate definition, JsonElement model, RenderTarget target);

    /// <summary>Validates a template against the documented model of its kind.</summary>
    /// <param name="definition">The template.</param>
    /// <returns>The problems (empty when valid).</returns>
    IReadOnlyList<TemplateProblem> Validate(NotificationTemplate definition);
}
