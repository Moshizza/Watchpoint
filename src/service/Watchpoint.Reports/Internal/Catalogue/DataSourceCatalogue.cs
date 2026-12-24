using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Catalogue;

/// <summary>The data sources of the node by key (spec RPT §5).</summary>
internal sealed class DataSourceCatalogue(IEnumerable<IReportDataSource> sources)
{
    private readonly Dictionary<string, IReportDataSource> _sources = sources.ToDictionary(s => s.Descriptor.Key, StringComparer.Ordinal);

    public IReadOnlyCollection<IReportDataSource> All => _sources.Values;

    /// <summary>Where a template arranges its data by a person: the JSON pointers. Such a report is about named people.</summary>
    public IEnumerable<string> ByPerson(IReadOnlyList<ReportBlock?>? blocks, string path = "/blocks")
    {
        for (var i = 0; i < (blocks?.Count ?? 0); i++)
        {
            var at = $"{path}/{i}";
            switch (blocks![i])
            {
                case ChartBlock chart:
                    if (Person(chart.Data, chart.X))
                    {
                        yield return at + "/x";
                    }

                    if (Person(chart.Data, chart.SplitBy))
                    {
                        yield return at + "/splitBy";
                    }

                    break;
                case GroupBlock group:
                    if (Person(group.Data, group.By))
                    {
                        yield return at + "/by";
                    }

                    foreach (var inner in ByPerson(group.Blocks, at + "/blocks"))
                    {
                        yield return inner;
                    }

                    break;
                default:
                    break;
            }
        }

        bool Person(DataBinding? data, string? column) => Find(data?.Source)?.Descriptor.Columns.Any(c => c.Person && c.Name == column) == true;
    }

    public IReportDataSource? Find(string? key) => key is null ? null : _sources.GetValueOrDefault(key);
}
