namespace Watchpoint.Automations.Internal.Document;

/// <summary>A text with placeholders such as <c>{{trigger.device}}</c> (spec AUT §4.1): names only, never an expression.</summary>
/// <param name="Source">The text as written.</param>
/// <param name="Parts">Its parts in order.</param>
internal sealed record TextTemplate(string Source, IReadOnlyList<TemplatePart> Parts)
{
    private const string Open = "{{";
    private const string Close = "}}";

    /// <summary>Gets a value indicating whether there is no placeholder.</summary>
    public bool IsPlain => Parts.All(p => p.Placeholder is null);

    /// <summary>Gets the placeholder when the text is nothing but one: then its value keeps its type.</summary>
    public string? Single => Parts is [{ Placeholder: { } name }] ? name : null;

    /// <summary>Gets the names of the placeholders.</summary>
    public IEnumerable<string> Placeholders => Parts.Select(p => p.Placeholder).OfType<string>();

    /// <summary>Reads a text.</summary>
    /// <param name="source">The text.</param>
    /// <returns>The template, or <see langword="null"/> when a placeholder is not closed or is not a name.</returns>
    public static TextTemplate? Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        List<TemplatePart> parts = [];
        var at = 0;
        while (at < source.Length)
        {
            var open = source.IndexOf(Open, at, StringComparison.Ordinal);
            if (open < 0)
            {
                parts.Add(new TemplatePart(source[at..], null));
                break;
            }

            var close = source.IndexOf(Close, open, StringComparison.Ordinal);
            if (close < 0)
            {
                return null;
            }

            if (open > at)
            {
                parts.Add(new TemplatePart(source[at..open], null));
            }

            var name = source[(open + Open.Length)..close].Trim();
            if (!name.Split('.').All(IsName) || !name.Contains('.', StringComparison.Ordinal))
            {
                return null;
            }

            parts.Add(new TemplatePart(null, name));
            at = close + Close.Length;
        }

        return new TextTemplate(source, parts);
    }

    private static bool IsName(string text) => text.Length > 0 && !char.IsAsciiDigit(text[0]) && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}

/// <summary>A part of a template: a text or a placeholder.</summary>
/// <param name="Text">The text.</param>
/// <param name="Placeholder">The name between the braces.</param>
internal sealed record TemplatePart(string? Text, string? Placeholder);
