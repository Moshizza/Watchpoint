using System.Text.RegularExpressions;
using Shouldly;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Rendering;
using Xunit;

namespace Watchpoint.Reports.Tests;

/// <summary>The document (spec RPT §6.2).</summary>
public sealed partial class HtmlTests
{
    private const string Attack = "<script>alert(1)</script>\"'><img src=x onerror=y> [a](javascript:z) **b** {{param.note}}";

    private static readonly DateTimeOffset _day = new(2026, 12, 20, 23, 0, 0, TimeSpan.Zero);

    private static FakeSource Doors() => new("test", R.Columns)
    {
        Rows =
        [
            [_day, "Door 1", "alarms.bands.critical", 1234L, 3L, 95.4], [_day, Attack, "alarms.bands.low", 2L, null, 3725.0], [_day.AddDays(1), "بوابة", "alarms.bands.low", 4L, 1L, null],
        ],
    };

    private static ReportTemplate All() => R.Template(
        new TitleBlock("h", R.Text("Doors of {{site.name}}, note {{param.note}}")),
        new TextBlock("x", R.Text("From **{{range.from}}** to {{range.to}}: {{param.note}}\n\n- one\n- `{{param.note}}`\n\n<b onclick=x>raw</b> [link](https://example.org) ![image](https://example.org/x.png) <https://example.org>")),
        new KpiBlock("k", [new(R.Text("Alarms"), R.Data(), "raised", Compare: true), new(R.Text("Mean"), R.Data(), "acknowledgeMean", Aggregate.Average), new(R.Text("Max"), R.Data(), "closed", Aggregate.Max)]),
        new TableBlock("t", R.Data(), Title: R.Text("Doors"), Totals: ["raised"]),
        new ChartBlock("c", R.Data(), ChartKind.Bar, "source", ["raised"]),
        new GroupBlock("g", R.Data(), "source", [new TitleBlock("gh", R.Text("Door {{group}}"), 2), new TableBlock("gt", R.Data(), [new("raised")])]));

    [Fact]
    public async Task RPT_U_014_Text_from_outside_is_never_markup()
    {
        var html = await R.HtmlAsync(All(), Doors(), parameters: $$"""{"note":{{System.Text.Json.JsonSerializer.Serialize(Attack)}}}""");
        Tags().Matches(html).Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().Except(
        [
            "html", "head", "meta", "title", "style", "body", "header", "h1", "h2", "h3", "dl", "div", "dt", "dd", "bdi", "main", "section", "p", "strong", "ul", "li", "code", "table", "caption", "thead", "tr", "th",
            "tbody", "td", "tfoot", "figure", "figcaption", "svg", "desc", "path", "line", "text", "details", "summary",
        ]).ShouldBeEmpty();
        html.ShouldNotContain("onerror=y>");
        html.ShouldNotContain("href");
        html.ShouldNotContain("src=\"");
        html.ShouldContain("&lt;script&gt;alert(1)&lt;/script&gt;");

        // A link and an image are their text; HTML in Markdown is text; a value is not read as Markdown nor for placeholders.
        html.ShouldContain("raw&lt;/b&gt; link image https://example.org");
        html.ShouldContain("**b** {{param.note}}");
        html.ShouldContain("default-src &#39;none&#39;");
    }

    /// <summary>One text for each kind that the pipeline reads; <c>§</c> is where a text of the author stands.</summary>
    private static readonly Dictionary<string, string> _kinds = new()
    {
        ["ThematicBreakParser"] = "a\n\n---\n\n§",
        ["HeadingBlockParser"] = "# §\n\n§\n===\n",
        ["QuoteBlockParser"] = "> §",
        ["ListBlockParser"] = "- §\n- b\n\n3. §\n4. b",
        ["HtmlBlockParser"] = "<div>§</div>",
        ["FencedCodeBlockParser"] = "```§\n§\n```",
        ["IndentedCodeBlockParser"] = "a\n\n    §",
        ["ParagraphBlockParser"] = "§",
        ["HtmlEntityParser"] = "&lt;b&gt; &#60;b&#62; &#x3c;b&#x3e; &LT;b&GT; &quot;&amp;§",
        ["LinkInlineParser"] = "[§](https://a.example/§ \"§\") ![§](§) [§][r]\n\n[r]: https://a.example/§ '§'",
        ["EscapeInlineParser"] = "\\<b\\> \\§ a\\\nb",
        ["EmphasisInlineParser"] = "*§* **§** ***§***",
        ["CodeInlineParser"] = "`§` ``a`§``",
        ["AutolinkInlineParser"] = "<https://a.example/?§> <a@a.example>",
        ["LineBreakInlineParser"] = "§  \n§",
        ["LiteralInlineParser"] = "§",
    };

    [Fact]
    public void RPT_U_014_Every_kind_of_Markdown_writes_only_its_own_tags()
    {
        // A kind that is added to the pipeline must be added here.
        MarkdownText.Kinds().BlockParsers.Select(p => p.GetType().Name).Concat(MarkdownText.Kinds().InlineParsers.Select(p => p.GetType().Name)).ShouldBeSubsetOf(_kinds.Keys);

        foreach (var (kind, sample) in _kinds)
        {
            foreach (var text in new[] { "<img src=x onerror=y>", "&lt;img src=x&gt;", "&#60;img src=x&#62;", "&#x3C;img src=x&#x3E;", "\\<img src=x\\>", "\"><img src=x>", "{{param.note}}", "&#60;{{param.note}}&#62;" })
            {
                var html = MarkdownText.ToHtml(sample.Replace("§", text, StringComparison.Ordinal), _ => "&lt;b&gt;<img src=x>");
                Tag().Replace(html, string.Empty).ShouldNotContain('<', $"{kind}: {text} gave {html}");
                Tag().Replace(html, string.Empty).ShouldNotContain('>', $"{kind}: {text} gave {html}");
            }
        }

        MarkdownText.ToHtml("&lt;b&gt; &amp;lt; &eacute;", _ => null).ShouldBe("<p>&lt;b&gt; &amp;lt; é</p>\n");
    }

    [System.Text.RegularExpressions.GeneratedRegex("""</?(p|h[1-6]|ul|ol( start="[0-9]+")?|li|em|strong|code|pre|blockquote|br /|hr /)>""")]
    private static partial System.Text.RegularExpressions.Regex Tag();

    [Fact]
    public void RPT_U_014_Characters_no_document_may_hold_are_replaced() =>
        Html.Encode("a\0b\u001b[1m\u0085" + "c\ud800d" + "\ud83d\ude80\tx").ShouldBe("a\ufffdb\ufffd[1m\ufffdc\ufffdd\ud83d\ude80\tx");

    [Theory]
    [InlineData("en", "ltr", "1,234", "1 h 2 min", "21 Dec 2026", "17 Dec 2026 – 23 Dec 2026", "Critical")]
    [InlineData("fr", "ltr", "1\u202f234", "1 h 2 min", "21/12/2026", "17/12/2026 – 23/12/2026", "Critique")]
    [InlineData("ar", "rtl", "1,234", "1 س 2 د", "21/12/2026", "17/12/2026 – 23/12/2026", "حرجة")]
    public async Task RPT_U_015_Values_are_in_the_language_and_time_zone_of_the_report(string culture, string direction, string number, string duration, string day, string range, string band)
    {
        var html = await R.HtmlAsync(All(), Doors(), culture);
        html.ShouldContain($"<html lang=\"{culture}\" dir=\"{direction}\">");
        foreach (var text in new[] { number, duration.Replace("1 ", "1\u00a0", StringComparison.Ordinal).Replace("2 ", "2\u00a0", StringComparison.Ordinal), day, range, band, "Europe/Paris" })
        {
            html.ShouldContain($"<bdi>{text}</bdi>");
        }

        // The same moment is another day elsewhere.
        (await R.HtmlAsync(All(), Doors(), culture, "Asia/Tokyo")).ShouldNotContain($"<bdi>{day}</bdi></td><td><bdi>Door 1");
    }

    [Theory]
    [InlineData(1, "100%")]
    [InlineData(0.999999, "99.99%")]
    [InlineData(0.9512, "95.1%")]
    [InlineData(-0.5, "-50%")]
    public void RPT_U_015_A_share_near_the_whole_is_not_the_whole(double value, string text) =>
        new ValueFormatter("en", "UTC", new ReportTexts().For("en")).Number(value, DataType.Percent).ShouldBe(text);

    [Theory]
    [InlineData("en")]
    [InlineData("ar")]
    public async Task RPT_U_015_The_document_is_the_reference(string culture) => R.Golden($"document-{culture}.html", await R.HtmlAsync(All(), Doors(), culture, parameters: """{"note":"All & sundry"}"""));

    [Fact]
    public async Task RPT_U_017_A_key_figure_compares_with_the_period_before()
    {
        var source = Doors();
        source.Answer = (arguments, _) => Task.FromResult<Kernel.Results.Result<DataSet>>(new DataSet(R.Columns,
            [[null, null, null, arguments["range"].GetProperty("to").GetDateTimeOffset() > _day ? 150L : 120L, null, null]]));
        var template = R.Template(new KpiBlock("k", [new(R.Text("Alarms"), R.Data(), "raised", Compare: true), new(R.Text("Closed"), R.Data(), "closed", Compare: true), new(R.Text("Time"), R.Data(), "acknowledgeMean", Aggregate.First)]));
        var html = await R.HtmlAsync(template, source);
        html.ShouldContain("<div class=\"value\">150</div><div class=\"before\">Period before: <bdi>120 (\u2066+25%\u2069)</bdi></div>");

        // Nothing to count is zero; a time that nobody took is unknown.
        html.ShouldContain("<div class=\"value\">0</div><div class=\"before\">Period before: <bdi>0</bdi></div>");
        html.ShouldContain("<div class=\"value\">–</div>");
    }

    [Fact]
    public async Task RPT_U_018_A_group_repeats_its_blocks_with_the_rows_of_each_value()
    {
        var html = await R.HtmlAsync(All(), Doors());
        var groups = html.Split("<section class=\"group\">")[1..];
        groups.Length.ShouldBe(3);
        groups[0].ShouldContain("<h3>Door Door 1</h3>");
        groups[0].ShouldContain("<bdi>1,234</bdi>");
        groups[0].ShouldNotContain("<bdi>4</bdi>");
        groups[2].ShouldContain("بوابة");
        groups[2].ShouldContain("<bdi>4</bdi>");
    }

    [Fact]
    public async Task RPT_U_012_A_table_that_was_cut_says_so()
    {
        var source = new FakeSource("test", R.Columns) { Rows = [.. Enumerable.Range(0, 30).Select(i => new object?[] { null, "Door " + i, null, 1L, 1L, null })] };
        var template = R.Template(new TableBlock("t", R.Data()));
        var html = await R.HtmlAsync(template, source, rows: 10);
        RowsOf(html).ShouldBe(10);
        html.ShouldContain("Only the first 10 rows are shown.");
        (await R.HtmlAsync(template, source, rows: 30)).ShouldNotContain("Only the first");
        (await R.HtmlAsync(R.Template(new TableBlock("t", R.Data(), MaxRows: 5)), source)).ShouldContain("Only the first 5 rows are shown.");
        (await R.HtmlAsync(template, new FakeSource("test", R.Columns))).ShouldContain("No data in this period.");
    }

    [Fact]
    public async Task RPT_U_012_All_tables_together_are_limited()
    {
        var source = new FakeSource("test", R.Columns) { Rows = [.. Enumerable.Range(0, 5000).Select(i => new object?[] { null, "Door " + i, null, 1L, 1L, null })] };
        var html = await R.HtmlAsync(R.Template([.. Enumerable.Range(0, 20).Select(i => new TableBlock("t" + i, R.Data()))]), source, rows: 5000);
        (RowsOf(html) * R.Columns.Count).ShouldBeInRange(HtmlRenderer.MaxCells - 6, HtmlRenderer.MaxCells);
        html.ShouldContain("Only the first 0 rows are shown.");
    }

    private static int RowsOf(string html) => Regex.Count(html, "^<tr>", RegexOptions.Multiline);

    [GeneratedRegex("<([a-zA-Z][a-zA-Z0-9]*)")]
    private static partial Regex Tags();
}
