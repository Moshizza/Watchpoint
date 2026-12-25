using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Kernel.Text;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Catalogue;

namespace Watchpoint.Reports.Internal.Model;

/// <summary>A problem of a template.</summary>
/// <param name="Path">The JSON pointer.</param>
/// <param name="Reason">A stable word for what is wrong.</param>
internal sealed record TemplateProblem(string Path, string Reason);

/// <summary>Checks a template against the catalogue (spec RPT §4), before it is published and again before it runs.</summary>
internal sealed partial class TemplateValidator(DataSourceCatalogue catalogue)
{
    public const int MaxBlocks = 100;
    public const int MaxDepth = 3;
    public const int MaxParameters = 20;
    public const int MaxTextLength = 20_000;

    public IReadOnlyList<TemplateProblem> Validate(ReportTemplate? template)
    {
        if (template is null)
        {
            return [new("", "missing")];
        }

        var check = new Check(catalogue);
        if (template.Key is null || !KeyPattern().IsMatch(template.Key))
        {
            check.Add("/key", "format");
        }

        check.Text("/name", template.Name, 200);
        check.Text("/description", template.Description, 2000, required: false);
        check.Parameters(template.Parameters);
        check.Blocks("/blocks", template.Blocks, 1);
        if (template.Page is null || !Enum.IsDefined(template.Page.Size) || !Enum.IsDefined(template.Page.Orientation))
        {
            check.Add("/page", "missing");
        }
        else
        {
            check.Text("/page/footer", template.Page.Footer, 200, required: false);
        }

        return check.Problems;
    }

    [GeneratedRegex("^[a-z][a-zA-Z0-9]*(\\.[a-z][a-zA-Z0-9]*){0,4}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^[a-z][a-zA-Z0-9]{0,31}$")]
    private static partial Regex NamePattern();

    private sealed class Check(DataSourceCatalogue catalogue)
    {
        private readonly List<TemplateProblem> _problems = [];
        private readonly Dictionary<string, ReportParameter> _parameters = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
        private int _blocks;

        public IReadOnlyList<TemplateProblem> Problems => _problems;

        public void Add(string path, string reason) => _problems.Add(new(path, reason));

        public void Text(string path, LocalizedName? text, int max, bool required = true)
        {
            if (text is null)
            {
                if (required)
                {
                    Add(path, "missing");
                }

                return;
            }

            if (required && string.IsNullOrWhiteSpace(text.Default))
            {
                Add(path, "missing");
            }

            foreach (var value in text.Translations.Values.Prepend(text.Default))
            {
                if (value.Length > max)
                {
                    Add(path, "too_long");
                }

                foreach (var name in Placeholders.ParametersOf(value))
                {
                    if (!_parameters.ContainsKey(name))
                    {
                        Add(path, "parameter_unknown:" + name);
                    }
                }

                foreach (var unknown in Placeholders.UnknownOf(value))
                {
                    Add(path, "placeholder_unknown:" + unknown);
                }
            }
        }

        public void Parameters(IReadOnlyList<ReportParameter>? parameters)
        {
            if (parameters is null || parameters.Count > MaxParameters)
            {
                Add("/parameters", parameters is null ? "missing" : "too_many");
                return;
            }

            for (var i = 0; i < parameters.Count; i++)
            {
                var (path, p) = ($"/parameters/{i}", parameters[i]);
                if (p?.Name is null || !NamePattern().IsMatch(p.Name))
                {
                    Add(path + "/name", "format");
                    continue;
                }

                if (!_parameters.TryAdd(p.Name, p))
                {
                    Add(path + "/name", "duplicate");
                }

                if (!Enum.IsDefined(p.Kind) || p.Kind == ParameterKind.Property)
                {
                    Add(path + "/kind", "unknown");
                    continue;
                }

                Text(path + "/label", p.Label, 200);
                if (p.Kind == ParameterKind.Enum && p.Options is not { Count: > 0 })
                {
                    Add(path + "/options", "missing");
                }
                else if (p.Default is { ValueKind: not JsonValueKind.Null } value && CheckValue(p.Kind, p.Options, value) is { } reason)
                {
                    Add(path + "/default", reason);
                }
            }
        }

        public void Blocks(string path, IReadOnlyList<ReportBlock>? blocks, int depth)
        {
            if (blocks is not { Count: > 0 })
            {
                Add(path, "missing");
                return;
            }

            if (depth > MaxDepth)
            {
                Add(path, "too_deep");
                return;
            }

            for (var i = 0; i < blocks.Count; i++)
            {
                if (++_blocks > MaxBlocks)
                {
                    Add(path, "too_many");
                    return;
                }

                Block($"{path}/{i}", blocks[i], depth);
            }
        }

        private void Block(string path, ReportBlock? block, int depth)
        {
            if (block?.Id is null || !NamePattern().IsMatch(block.Id))
            {
                Add(path + "/id", "format");
                return;
            }

            if (!_ids.Add(block.Id))
            {
                Add(path + "/id", "duplicate");
            }

            switch (block)
            {
                case TitleBlock title:
                    Text(path + "/text", title.Text, 500);
                    if (title.Level is < 1 or > 3)
                    {
                        Add(path + "/level", "range");
                    }

                    break;
                case TextBlock text:
                    Text(path + "/markdown", text.Markdown, MaxTextLength);
                    break;
                case KpiBlock kpi:
                    Kpis(path + "/items", kpi.Items);
                    break;
                case TableBlock table:
                    Table(path, table);
                    break;
                case ChartBlock chart:
                    Chart(path, chart);
                    break;
                case GroupBlock group:
                    if (Data(path + "/data", group.Data) is { } grouped)
                    {
                        Column(path + "/by", grouped, group.By, numeric: false);
                    }

                    Blocks(path + "/blocks", group.Blocks, depth + 1);
                    break;
                default:
                    break;
            }
        }

        private void Kpis(string path, IReadOnlyList<KpiItem>? items)
        {
            if (items is not { Count: > 0 and <= 12 })
            {
                Add(path, items is { Count: > 12 } ? "too_many" : "missing");
                return;
            }

            for (var i = 0; i < items.Count; i++)
            {
                var (at, item) = ($"{path}/{i}", items[i]);
                Text(at + "/label", item.Label, 200);
                if (!Enum.IsDefined(item.Aggregate))
                {
                    Add(at + "/aggregate", "unknown");
                }

                if (Data(at + "/data", item.Data) is not { } source)
                {
                    continue;
                }

                Column(at + "/column", source, item.Column, numeric: true);
                if (item.Compare && !source.Arguments.Any(a => a.Kind == ParameterKind.TimeRange))
                {
                    Add(at + "/compare", "no_time_range");
                }
            }
        }

        private void Table(string path, TableBlock table)
        {
            Text(path + "/title", table.Title, 200, required: false);
            if (table.MaxRows is < 1)
            {
                Add(path + "/maxRows", "range");
            }

            if (Data(path + "/data", table.Data) is not { } source)
            {
                return;
            }

            for (var i = 0; i < (table.Columns?.Count ?? 0); i++)
            {
                Column($"{path}/columns/{i}/name", source, table.Columns![i].Name, numeric: false);
                Text($"{path}/columns/{i}/label", table.Columns[i].Label, 200, required: false);
            }

            for (var i = 0; i < (table.Totals?.Count ?? 0); i++)
            {
                Column($"{path}/totals/{i}", source, table.Totals![i], numeric: true);
            }
        }

        private void Chart(string path, ChartBlock chart)
        {
            Text(path + "/title", chart.Title, 200, required: false);
            if (!Enum.IsDefined(chart.Kind))
            {
                Add(path + "/kind", "unknown");
            }

            if (Data(path + "/data", chart.Data) is not { } source)
            {
                return;
            }

            Column(path + "/x", source, chart.X, numeric: false);
            if (chart.Series is not { Count: > 0 and <= 12 })
            {
                Add(path + "/series", chart.Series is { Count: > 12 } ? "too_many" : "missing");
                return;
            }

            for (var i = 0; i < chart.Series.Count; i++)
            {
                Column($"{path}/series/{i}", source, chart.Series[i], numeric: true);
            }

            if (chart.SplitBy is not null)
            {
                Column(path + "/splitBy", source, chart.SplitBy, numeric: false);
            }

            if (chart.Series.Count != 1 && (chart.SplitBy is not null || chart.Kind is ChartKind.Pie))
            {
                Add(path + "/series", "one_only");
            }

            if (chart.Kind == ChartKind.Heatmap && chart.SplitBy is null)
            {
                Add(path + "/splitBy", "missing");
            }
        }

        private void Column(string path, DataSourceDescriptor source, string? name, bool numeric)
        {
            var column = source.Columns.FirstOrDefault(c => c.Name == name);
            if (column is null)
            {
                Add(path, "column_unknown");
            }
            else if (numeric && !column.Numeric)
            {
                Add(path, "column_not_numeric");
            }
        }

        // A calendar in a template would not keep it from being deleted (SCH §7): it is chosen for the report.
        private static string? CheckValue(ParameterKind kind, IReadOnlyList<string>? options, JsonElement value) =>
            ParameterValues.Check(kind, options, value) ?? (kind == ParameterKind.TimeRange && ReportRange.Parse(value)?.CalendarKey is not null ? "calendar" : null);

        private DataSourceDescriptor? Data(string path, DataBinding? data)
        {
            if (catalogue.Find(data?.Source)?.Descriptor is not { } source)
            {
                Add(path + "/source", data?.Source is null ? "missing" : "source_unknown");
                return null;
            }

            var arguments = data!.Arguments ?? new Dictionary<string, JsonElement>();
            foreach (var name in arguments.Keys.Where(n => source.Arguments.All(a => a.Name != n)))
            {
                Add($"{path}/arguments/{name}", "argument_unknown");
            }

            foreach (var argument in source.Arguments)
            {
                var at = $"{path}/arguments/{argument.Name}";
                if (!arguments.TryGetValue(argument.Name, out var value) || value.ValueKind == JsonValueKind.Null)
                {
                    if (argument.Required)
                    {
                        Add(at, "missing");
                    }
                }
                else if (Placeholders.WholeParameter(value) is { } name)
                {
                    if (!_parameters.TryGetValue(name, out var parameter))
                    {
                        Add(at, "parameter_unknown:" + name);
                    }
                    else if (parameter.Kind != argument.Kind)
                    {
                        Add(at, "parameter_kind");
                    }
                    else if (argument.Kind == ParameterKind.Enum && parameter.Options?.Except(argument.Options ?? [], StringComparer.Ordinal).Any() == true)
                    {
                        Add(at, "option_unknown");
                    }
                }
                else if (CheckValue(argument.Kind, argument.Options, value) is { } reason)
                {
                    Add(at, reason);
                }
            }

            return source;
        }
    }
}
