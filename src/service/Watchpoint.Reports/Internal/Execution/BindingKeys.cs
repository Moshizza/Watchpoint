using System.Text;
using System.Text.Json;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Model;

namespace Watchpoint.Reports.Internal.Execution;

/// <summary>A binding with the values of its parameters: what a source is asked, once.</summary>
internal sealed record ResolvedBinding(string Key, IReportDataSource Source, IReadOnlyDictionary<string, JsonElement> Arguments);

/// <summary>Fills the parameters into bindings; bindings that ask the same have the same key, so that the source is asked once.</summary>
internal sealed class BindingKeys(DataSourceCatalogue catalogue, IReadOnlyDictionary<string, JsonElement> parameters)
{
    public string Of(DataBinding binding, bool previous) => Resolve(binding, previous).Key;

    /// <summary>The binding with its values.</summary>
    /// <param name="binding">The binding.</param>
    /// <param name="previous">Whether time ranges move to the period before, of the same length.</param>
    public ResolvedBinding Resolve(DataBinding binding, bool previous)
    {
        var source = catalogue.Find(binding.Source)!;
        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var key = new StringBuilder(binding.Source);
        foreach (var argument in source.Descriptor.Arguments)
        {
            if (!binding.Arguments.TryGetValue(argument.Name, out var value)
                || (Placeholders.WholeParameter(value) is { } name && !parameters.TryGetValue(name, out value))
                || value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (previous && argument.Kind == ParameterKind.TimeRange && ReportRange.Parse(value) is { From: { } from, To: { } to })
            {
                value = ReportRange.ToJson(from - (to - from), from);
            }

            arguments[argument.Name] = value;
            key.Append('|').Append(argument.Name).Append('=').Append(value.GetRawText());
        }

        return new ResolvedBinding(key.ToString(), source, arguments);
    }

    /// <summary>The bindings of a template, those of key figures with a comparison also for the period before.</summary>
    public IEnumerable<ResolvedBinding> All(IEnumerable<ReportBlock> blocks) => blocks.SelectMany(Of);

    private IEnumerable<ResolvedBinding> Of(ReportBlock block) => block switch
    {
        KpiBlock kpi => kpi.Items.SelectMany(i => i.Compare ? new[] { Resolve(i.Data, false), Resolve(i.Data, true) } : [Resolve(i.Data, false)]),
        TableBlock table => [Resolve(table.Data, false)],
        ChartBlock chart => [Resolve(chart.Data, false)],
        GroupBlock group => All(group.Blocks).Prepend(Resolve(group.Data, false)),
        _ => [],
    };
}
