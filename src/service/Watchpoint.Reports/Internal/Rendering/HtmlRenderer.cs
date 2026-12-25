using System.Globalization;
using System.Text;
using Watchpoint.Kernel.Text;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Model;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>
/// A report as one HTML document (spec RPT §6.2): no scripts, nothing loaded from elsewhere, every value encoded by <see cref="Html"/>. The
/// document says so itself with a content policy, for whoever opens it as a file.
/// </summary>
internal sealed class HtmlRenderer(ReportTexts texts)
{
    /// <summary>The most values of all tables together; later tables are cut and say so.</summary>
    public const int MaxCells = 200_000;

    /// <summary>The same for paper: the browser needs about 45 MB for 1,000 values.</summary>
    public const int MaxPaperCells = 12_000;

    /// <summary>The most repetitions of a group.</summary>
    public const int MaxGroups = 100;

    private const string Policy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; base-uri 'none'; form-action 'none'";

    private static readonly string _css = Resource("report.css");

    /// <summary>The document for the screen.</summary>
    public string Render(ReportData report, CancellationToken ct = default) => Render(report, print: false, ct);

    /// <summary>The document for paper: with its page, its fonts, the head and foot of each page.</summary>
    public string RenderForPaper(ReportData report, CancellationToken ct = default) => Render(report, print: true, ct);

    private string Render(ReportData report, bool print, CancellationToken ct)
    {
        var format = new ValueFormatter(report.Culture, report.TimeZone, texts.For(report.Culture));
        return new Document(report, format, ct) { Print = print }.Render();
    }

    internal static string Resource(string name)
    {
        using var reader = new StreamReader(typeof(HtmlRenderer).Assembly.GetManifestResourceStream("Watchpoint.Reports." + name)!);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private sealed class Document(ReportData report, ValueFormatter format, CancellationToken ct)
    {
        private readonly StringBuilder _html = new();
        private readonly List<(string Key, int Column, object? Value)> _groups = [];
        private int _cells;
        private int _charts;

        public bool Print { get; init; }

        private int Most => Print ? MaxPaperCells : MaxCells;

        public string Render()
        {
            var name = report.Template.Name.Resolve(format.Culture);
            _html.Append("<!DOCTYPE html>\n<html lang=\"").Append(format.Culture).Append("\" dir=\"").Append(format.RightToLeft ? "rtl" : "ltr").Append("\"><head><meta charset=\"utf-8\">")
                .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"").Append(Html.Encode(Policy)).Append("\"><title>").Append(Html.Encode(name)).Append("</title><style>")
                .Append(_css).Append(Print ? Paper.Css(report, Fill, format) : string.Empty).Append("</style></head><body>\n<header><h1>").Append(Html.Encode(name)).Append("</h1><dl>");
            Fact("reports.site", report.SiteName);
            foreach (var parameter in report.Template.Parameters)
            {
                if (report.Texts.GetValueOrDefault(parameter.Name) is { Length: > 0 } value)
                {
                    Term(parameter.Label.Resolve(format.Culture), value);
                }
            }

            Fact("reports.generatedAt", format.Time(report.GeneratedAt));
            Fact("reports.timeZone", report.TimeZone);
            _html.Append("</dl></header>\n<main>\n");
            Blocks(report.Template.Blocks);
            foreach (var note in report.Notes)
            {
                Note(format.Texts.Of(note));
            }

            _html.Append("</main>\n");
            if (!Print && report.Template.Page.Footer is { } footer)
            {
                _html.Append("<footer>").Append(Html.Encode(Fill(footer))).Append("</footer>\n");
            }

            return _html.Append("</body></html>\n").ToString();
        }

        private void Fact(string key, string value) => Term(format.Texts.Of(key), value);

        private void Term(string label, string value) => _html.Append("<div><dt>").Append(Html.Encode(label)).Append("</dt><dd><bdi>").Append(Html.Encode(value)).Append("</bdi></dd></div>");

        private void Blocks(IReadOnlyList<ReportBlock> blocks)
        {
            foreach (var block in blocks)
            {
                ct.ThrowIfCancellationRequested();
                switch (block)
                {
                    case TitleBlock title:
                        var level = (title.Level + 1).ToString(CultureInfo.InvariantCulture);
                        _html.Append("<h").Append(level).Append('>').Append(Html.Encode(Fill(title.Text))).Append("</h").Append(level).Append(">\n");
                        break;
                    case TextBlock text:
                        _html.Append("<section class=\"text\">").Append(MarkdownText.ToHtml(text.Markdown.Resolve(format.Culture), Placeholder)).Append("</section>\n");
                        break;
                    case KpiBlock kpi:
                        Kpis(kpi);
                        break;
                    case TableBlock table:
                        Table(table);
                        break;
                    case ChartBlock chart:
                        Chart(chart);
                        break;
                    case GroupBlock group:
                        Group(group);
                        break;
                    case PageBreakBlock:
                        _html.Append("<div class=\"break\"></div>\n");
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown block {block.GetType().Name}.");
                }
            }
        }

        private void Kpis(KpiBlock kpi)
        {
            _html.Append("<section class=\"kpis\">");
            foreach (var item in kpi.Items)
            {
                var data = View(item.Data);
                var type = data.Columns[data.IndexOf(item.Column)].Type;
                var value = Aggregates.Of(data, item.Column, item.Aggregate);
                _html.Append("<div class=\"kpi\"><div class=\"label\">").Append(Html.Encode(item.Label.Resolve(format.Culture))).Append("</div><div class=\"value\">")
                    .Append(Html.Encode(value is { } number ? format.Number(number, type) : "–")).Append("</div>");
                if (item.Compare)
                {
                    var before = Aggregates.Of(report.PreviousOf(item.Data), item.Column, item.Aggregate);
                    var text = before is { } old ? format.Number(old, type) : "–";
                    if (value is { } now && before is > 0 and var reference)
                    {
                        var change = (now - reference) / reference;
                        text += $" (\u2066{(change > 0 ? "+" : string.Empty)}{format.Number(change, DataType.Percent)}\u2069)";
                    }

                    _html.Append("<div class=\"before\">").Append(Html.Encode(format.Texts.Of("reports.before"))).Append(" <bdi>").Append(Html.Encode(text)).Append("</bdi></div>");
                }

                _html.Append("</div>");
            }

            _html.Append("</section>\n");

            // Below the figures, not as one more of them.
            NotesOf(kpi.Items.Select(i => (View(i.Data), (IEnumerable<string>)[i.Column])));
        }

        private void Table(TableBlock table)
        {
            var data = View(table.Data);
            var columns = (table.Columns is { Count: > 0 } chosen ? chosen : [.. data.Columns.Select(c => new TableColumn(c.Name))])
                .Select(c => (At: data.IndexOf(c.Name), Label: c.Label?.Resolve(format.Culture) ?? ColumnName(c.Name))).ToList();
            var most = Math.Min(Math.Min(table.MaxRows ?? int.MaxValue, report.TableRows), Math.Max(0, (Most - _cells) / columns.Count));
            var rows = Math.Min(data.Rows.Count, most);
            _cells += rows * columns.Count;
            _html.Append("<section class=\"table\"><table>");
            if (table.Title is { } title)
            {
                _html.Append("<caption>").Append(Html.Encode(Fill(title))).Append("</caption>");
            }

            _html.Append("<thead><tr>");
            foreach (var (at, label) in columns)
            {
                _html.Append("<th scope=\"col\"").Append(Class(data.Columns[at])).Append('>').Append(Html.Encode(label)).Append("</th>");
            }

            _html.Append("</tr></thead><tbody>\n");
            for (var i = 0; i < rows; i++)
            {
                if (i % 500 == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                _html.Append("<tr>");
                foreach (var (at, _) in columns)
                {
                    Cell(data.Columns[at], data.Rows[i][at]);
                }

                _html.Append("</tr>\n");
            }

            _html.Append("</tbody>");
            if (table.Totals is { Count: > 0 } totals && data.Rows.Count > 0)
            {
                _html.Append("<tfoot><tr>");
                for (var i = 0; i < columns.Count; i++)
                {
                    var column = data.Columns[columns[i].At];
                    if (totals.Contains(column.Name, StringComparer.Ordinal))
                    {
                        Cell(column, Aggregates.Of(data, column.Name, Aggregate.Sum));
                    }
                    else
                    {
                        _html.Append("<td>").Append(i == 0 ? Html.Encode(format.Texts.Of("reports.total")) : string.Empty).Append("</td>");
                    }
                }

                _html.Append("</tr></tfoot>");
            }

            _html.Append("</table>");
            if (data.Rows.Count == 0)
            {
                Note(format.Texts.Of("reports.noData"));
            }
            else if (rows < data.Rows.Count || data.Truncated)
            {
                Note(format.Texts.Of("reports.truncated", ("rows", format.Number(rows, DataType.WholeNumber))));
            }

            NotesOf((data, columns.Select(c => data.Columns[c.At].Name)));
            _html.Append("</section>\n");
        }

        private void Chart(ChartBlock block)
        {
            var data = View(block.Data);
            var id = "c" + (++_charts).ToString(CultureInfo.InvariantCulture);
            var model = ChartModel.Of(block, data, ColumnName, format);
            var title = block.Title is { } own ? Fill(own) : string.Join(", ", block.Series.Select(ColumnName));
            _html.Append("<section class=\"chart\"><figure><figcaption>").Append(Html.Encode(title)).Append("</figcaption>");
            if (model.Empty)
            {
                Note(format.Texts.Of("reports.noData"));
            }
            else
            {
                _html.Append(SvgChartRenderer.Render(model, id, title, format));
                if (model.Hidden > 0)
                {
                    Note(format.Texts.Of("reports.hiddenCategories", ("count", format.Number(model.Hidden, DataType.WholeNumber))));
                }

                if (data.Truncated)
                {
                    Note(format.Texts.Of("reports.truncated", ("rows", format.Number(data.Rows.Count, DataType.WholeNumber))));
                }

                Numbers(model);
            }

            NotesOf((data, block.Series));
            _html.Append("</figure></section>\n");
        }

        /// <summary>The numbers of a chart as a table, closed until asked for.</summary>
        private void Numbers(ChartModel model)
        {
            var cells = model.Categories.Count * (model.Series.Count + 1);
            if (_cells + cells > Most)
            {
                return;
            }

            _cells += cells;
            _html.Append("<details><summary>").Append(Html.Encode(format.Texts.Of("reports.numbers"))).Append("</summary><table><thead><tr><th></th>");
            foreach (var series in model.Series)
            {
                _html.Append("<th scope=\"col\" class=\"n\">").Append(Html.Encode(series.Name)).Append("</th>");
            }

            _html.Append("</tr></thead><tbody>");
            for (var i = 0; i < model.Categories.Count; i++)
            {
                _html.Append("<tr><th scope=\"row\"><bdi>").Append(Html.Encode(model.Categories[i])).Append("</bdi></th>");
                foreach (var series in model.Series)
                {
                    _html.Append("<td class=\"n\">").Append(series.Values[i] is { } value ? Html.Encode(format.Number(value, model.ValueType)) : string.Empty).Append("</td>");
                }

                _html.Append("</tr>");
            }

            _html.Append("</tbody></table></details>");
        }

        private void Group(GroupBlock group)
        {
            var data = View(group.Data);
            var column = data.IndexOf(group.By);
            var values = data.Rows.Select(r => r[column]).Distinct().ToList();
            var key = report.Keys.Of(group.Data, previous: false);
            foreach (var value in values.Take(MaxGroups))
            {
                _groups.Add((key, column, value));
                _html.Append("<section class=\"group\">\n");
                Blocks(group.Blocks);
                _html.Append("</section>\n");
                _groups.RemoveAt(_groups.Count - 1);
            }

            if (values.Count > MaxGroups)
            {
                Note(format.Texts.Of("reports.hiddenCategories", ("count", format.Number(values.Count - MaxGroups, DataType.WholeNumber))));
            }
        }

        /// <summary>The rows of a binding within the groups around the block.</summary>
        private DataSet View(DataBinding binding)
        {
            var data = report.Of(binding);
            var key = report.Keys.Of(binding, previous: false);
            var filters = _groups.Where(g => g.Key == key).ToList();
            return filters.Count == 0 ? data : data with { Rows = [.. data.Rows.Where(r => filters.All(f => Equals(r[f.Column], f.Value)))] };
        }

        private void Cell(DataColumn column, object? value)
        {
            _html.Append("<td").Append(Class(column)).Append('>');
            var text = Html.Encode(format.Format(value, column.Type));
            if (text.Length > 0)
            {
                _html.Append("<bdi>").Append(text).Append("</bdi>");
            }

            _html.Append("</td>");
        }

        /// <summary>The notes of the data of a block, each once, for the columns it shows.</summary>
        private void NotesOf(params IEnumerable<(DataSet Data, IEnumerable<string> Columns)> shown)
        {
            foreach (var note in shown.SelectMany(s => (s.Data.BlockNotes ?? []).Where(n => n.Column is null || s.Columns.Contains(n.Column, StringComparer.Ordinal))).Select(n => n.Key).Distinct(StringComparer.Ordinal))
            {
                Note(format.Texts.Of(note));
            }
        }

        private void Note(string text) => _html.Append("<p class=\"note\">").Append(Html.Encode(text)).Append("</p>");

        private string ColumnName(string column) => format.Texts.Of("reports.columns." + column);

        private string Fill(LocalizedName text) => Placeholders.Fill(text.Resolve(format.Culture), Placeholder);

        private string? Placeholder(string name) => name switch
        {
            Placeholders.SiteName => report.SiteName,
            Placeholders.RangeFrom => report.Range is { } range ? format.Day(range.From) : null,
            Placeholders.RangeTo => report.Range is { } range ? format.Last(range.To) : null,
            Placeholders.Group => _groups.Count > 0 ? GroupName(_groups[^1]) : null,
            _ => report.Texts.GetValueOrDefault(name["param.".Length..]),
        };

        private string GroupName((string Key, int Column, object? Value) group) =>
            format.Format(group.Value, report.Data[group.Key].Columns[group.Column].Type) is { Length: > 0 } text ? text : format.Texts.Of("reports.none");

        private static string Class(DataColumn column) => column.Numeric ? " class=\"n\"" : column.Type is DataType.Time or DataType.Date ? " class=\"t\"" : string.Empty;
    }
}
