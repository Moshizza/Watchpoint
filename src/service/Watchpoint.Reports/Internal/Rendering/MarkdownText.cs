using System.Globalization;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Watchpoint.Reports.Internal.Model;
using MarkdownRenderer = Markdig.Renderers.HtmlRenderer;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>
/// The Markdown of text blocks (spec RPT §6.2): paragraphs, headings, lists, emphasis, code, quotes. No HTML; a link or an image shows its text
/// only. Placeholders are filled in after the text was read as Markdown, so that a value is never markup.
/// </summary>
internal static class MarkdownText
{
    private static readonly MarkdownPipeline _pipeline = Kinds().Build();

    /// <summary>What a text can hold; a kind that is added here needs a writer below.</summary>
    internal static MarkdownPipelineBuilder Kinds() => new MarkdownPipelineBuilder().DisableHtml();

    public static string ToHtml(string markdown, Func<string, string?> placeholder)
    {
        var document = Markdown.Parse(markdown, _pipeline);
        foreach (var link in document.Descendants<LinkInline>().ToList())
        {
            foreach (var child in link.ToList())
            {
                child.Remove();
                link.InsertBefore(child);
            }

            link.Remove();
        }

        foreach (var link in document.Descendants<AutolinkInline>().ToList())
        {
            link.ReplaceBy(new LiteralInline(link.Url));
        }

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var renderer = new MarkdownRenderer(writer) { EnableHtmlEscape = false };
        _pipeline.Setup(renderer);

        // Only these write, and each encodes its text: a kind without a writer here leaves out its own markup, whatever the library does with it.
        renderer.ObjectRenderers.Clear();
        renderer.ObjectRenderers.AddRange(
        [
            new Literals(placeholder), new Entities(), new Code(placeholder), new Codes(placeholder), new Markdig.Renderers.Html.Inlines.EmphasisInlineRenderer(),
            new Markdig.Renderers.Html.Inlines.LineBreakInlineRenderer(), new Markdig.Renderers.Html.HeadingRenderer(), new Markdig.Renderers.Html.ListRenderer(),
            new Markdig.Renderers.Html.ParagraphRenderer(), new Markdig.Renderers.Html.QuoteBlockRenderer(), new Markdig.Renderers.Html.ThematicBreakRenderer(),
        ]);
        renderer.Render(document);
        return writer.ToString();
    }

    private static string Text(string text, Func<string, string?> placeholder) => Html.Encode(Placeholders.Fill(text, placeholder));

    private sealed class Literals(Func<string, string?> placeholder) : Markdig.Renderers.Html.HtmlObjectRenderer<LiteralInline>
    {
        protected override void Write(MarkdownRenderer renderer, LiteralInline obj) => renderer.Write(Text(obj.Content.ToString(), placeholder));
    }

    private sealed class Entities : Markdig.Renderers.Html.HtmlObjectRenderer<HtmlEntityInline>
    {
        protected override void Write(MarkdownRenderer renderer, HtmlEntityInline obj) => renderer.Write(Html.Encode(obj.Transcoded.ToString()));
    }

    private sealed class Code(Func<string, string?> placeholder) : Markdig.Renderers.Html.HtmlObjectRenderer<CodeInline>
    {
        protected override void Write(MarkdownRenderer renderer, CodeInline obj) => renderer.Write("<code>").Write(Text(obj.Content, placeholder)).Write("</code>");
    }

    private sealed class Codes(Func<string, string?> placeholder) : Markdig.Renderers.Html.HtmlObjectRenderer<CodeBlock>
    {
        protected override void Write(MarkdownRenderer renderer, CodeBlock obj) => renderer.Write("<pre>").Write(Text(obj.Lines.ToString(), placeholder)).Write("</pre>\n");
    }
}
