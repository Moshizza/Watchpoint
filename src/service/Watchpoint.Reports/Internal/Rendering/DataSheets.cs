using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Model;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>The rows of one table or chart, for CSV and XLSX.</summary>
/// <param name="Name">The title.</param>
/// <param name="Headings">The headings, one per column.</param>
/// <param name="Data">The rows.</param>
internal sealed record DataSheet(string Name, IReadOnlyList<string> Headings, DataSet Data);

/// <summary>What a report holds as data: every data set once, whatever shows it, with the columns that were asked for; the key figures as rows.</summary>
internal static class DataSheets
{
    public static IReadOnlyList<DataSheet> Of(ReportData report, ValueFormatter format)
    {
        Dictionary<string, (string Name, DataSet Data)> sheets = new(StringComparer.Ordinal);
        List<object?[]> figures = [];
        Collect(report.Template.Blocks);
        List<DataSheet> all = [];
        if (figures.Count > 0)
        {
            all.Add(new(format.Texts.Of("reports.figures"), [format.Texts.Of("reports.figure"), format.Texts.Of("reports.value"), format.Texts.Of("reports.valueBefore")],
                new DataSet([new("figure", DataType.Text), new("value", DataType.Number), new("before", DataType.Number)], figures)));
        }

        foreach (var (name, data) in sheets.Values)
        {
            // A source has columns for everything it can group by: those nobody asked for are empty.
            var used = Enumerable.Range(0, data.Columns.Count).Where(c => data.Rows.Count == 0 || data.Rows.Any(r => r[c] is not null)).ToList();
            all.Add(new(name, [.. used.Select(c => format.Texts.Of("reports.columns." + data.Columns[c].Name))],
                data with { Columns = [.. used.Select(c => data.Columns[c])], Rows = [.. data.Rows.Select(r => used.Select(c => r[c]).ToArray())] }));
        }

        return all;

        void Collect(IReadOnlyList<ReportBlock> blocks)
        {
            foreach (var block in blocks)
            {
                switch (block)
                {
                    case KpiBlock kpi:
                        figures.AddRange(kpi.Items.Select(i => new object?[]
                        {
                            i.Label.Resolve(format.Culture), Aggregates.Of(report.Of(i.Data), i.Column, i.Aggregate), i.Compare ? Aggregates.Of(report.PreviousOf(i.Data), i.Column, i.Aggregate) : null,
                        }));
                        break;
                    case TableBlock table:
                        Add(table.Data, table.Title?.Resolve(format.Culture));
                        break;
                    case ChartBlock chart:
                        Add(chart.Data, chart.Title?.Resolve(format.Culture));
                        break;
                    case GroupBlock group:
                        Collect(group.Blocks);
                        break;
                    default:
                        break;
                }
            }
        }

        void Add(DataBinding binding, string? title)
        {
            var name = title is null ? format.Texts.Of("reports.sources." + binding.Source + ".label")
                : Placeholders.Fill(title, p => p.StartsWith("param.", StringComparison.Ordinal) ? report.Texts.GetValueOrDefault(p["param.".Length..]) : p == Placeholders.SiteName ? report.SiteName : null).Trim();
            sheets.TryAdd(report.Keys.Of(binding, previous: false), (name.Length == 0 ? binding.Source : name, report.Of(binding)));
        }
    }
}
