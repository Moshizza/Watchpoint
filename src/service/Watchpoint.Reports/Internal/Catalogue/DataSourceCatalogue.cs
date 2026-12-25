using System.Text.Json;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Providers;

namespace Watchpoint.Reports.Internal.Catalogue;

/// <summary>The data sources of the node by key (spec RPT §5).</summary>
internal sealed class DataSourceCatalogue(IEnumerable<IReportDataSource> sources)
{
    private static readonly string[] _groupArguments = [SourceArguments.GroupByName, SourceArguments.ThenByName];
    private static readonly string[] _peopleArguments = [SourceArguments.UsersName, SourceArguments.UserGroupsName];
    private readonly Dictionary<string, IReportDataSource> _sources = sources.ToDictionary(s => s.Descriptor.Key, StringComparer.Ordinal);

    public IReadOnlyCollection<IReportDataSource> All => _sources.Values;

    /// <summary>Where a template arranges its data by a person, or chooses whose it is: the JSON pointers. Such a report is about named people.</summary>
    public IEnumerable<string> ByPerson(IReadOnlyList<ReportBlock?>? blocks, string path = "/blocks")
    {
        for (var i = 0; i < (blocks?.Count ?? 0); i++)
        {
            var at = $"{path}/{i}";
            foreach (var (data, place) in DataOf(blocks![i]))
            {
                foreach (var argument in _groupArguments.Where(a => Groups(data, a)).Concat(_peopleArguments.Where(a => Chosen(data, a))))
                {
                    yield return $"{at}{place}/arguments/{argument}";
                }
            }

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

        // A placeholder can become any of the groups when the report is made.
        bool Groups(DataBinding? data, string argument) => data?.Arguments is { } arguments && SourceArguments.TextOf(arguments, argument) is { } column
            && (column.Contains("{{", StringComparison.Ordinal) ? Find(data.Source)?.Descriptor.Columns.Any(c => c.Person) == true : Person(data, column));

        // A parameter without a value chooses nobody, but whoever runs the report can give it one.
        static bool Chosen(DataBinding? data, string argument) => data?.Arguments?.TryGetValue(argument, out var value) == true && value.ValueKind != JsonValueKind.Null;

        bool Person(DataBinding? data, string? column) => Find(data?.Source)?.Descriptor.Columns.Any(c => c.Person && c.Name == column) == true;
    }

    private static IEnumerable<(DataBinding? Data, string Place)> DataOf(ReportBlock? block) => block switch
    {
        TableBlock table => [(table.Data, "/data")],
        ChartBlock chart => [(chart.Data, "/data")],
        GroupBlock group => [(group.Data, "/data")],
        KpiBlock kpi => (kpi.Items ?? []).Select((item, i) => ((DataBinding?)item?.Data, $"/items/{i}/data")),
        _ => [],
    };

    public IReportDataSource? Find(string? key) => key is null ? null : _sources.GetValueOrDefault(key);
}
