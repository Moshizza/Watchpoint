using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Catalogue;

/// <summary>The data sources of the node by key (spec RPT §5).</summary>
internal sealed class DataSourceCatalogue(IEnumerable<IReportDataSource> sources)
{
    private readonly Dictionary<string, IReportDataSource> _sources = sources.ToDictionary(s => s.Descriptor.Key, StringComparer.Ordinal);

    public IReadOnlyCollection<IReportDataSource> All => _sources.Values;

    public IReportDataSource? Find(string? key) => key is null ? null : _sources.GetValueOrDefault(key);
}
