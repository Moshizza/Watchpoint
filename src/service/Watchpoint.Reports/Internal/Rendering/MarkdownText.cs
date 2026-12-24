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
    private static readonly MarkdownPipeline _pipeline = new MarkdownPipelineBuilder().DisableHtml().Build();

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
        renderer.ObjectRenderers.Replace<Markdig.Renderers.Html.Inlines.LiteralInlineRenderer>(new Literals(placeholder));
        renderer.ObjectRenderers.Replace<Markdig.Renderers.Html.Inlines.CodeInlineRenderer>(new Code(placeholder));
        renderer.ObjectRenderers.Replace<Markdig.Renderers.Html.CodeBlockRenderer>(new Codes(placeholder));
        renderer.Render(document);
        return writer.ToString();
    }

    private static string Text(string text, Func<string, string?> placeholder) => Html.Encode(Placeholders.Fill(text, placeholder));

    private sealed class Literals(Func<string, string?> placeholder) : Markdig.Renderers.Html.HtmlObjectRenderer<LiteralInline>
    {
        protected override void Write(MarkdownRenderer renderer, LiteralInline obj) => renderer.Write(Text(obj.Content.ToString(), placeholder));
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
