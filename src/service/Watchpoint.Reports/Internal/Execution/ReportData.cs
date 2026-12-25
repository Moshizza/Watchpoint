using System.Text.Json;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Execution;

/// <summary>What a run is asked for.</summary>
/// <param name="Template">The template.</param>
/// <param name="Parameters">The values given.</param>
/// <param name="Culture">The language.</param>
/// <param name="TimeZone">The IANA time zone.</param>
/// <param name="RowLimit">The most rows of each data set.</param>
internal sealed record ReportRequest(ReportTemplate Template, IReadOnlyDictionary<string, JsonElement> Parameters, string Culture, string TimeZone, int RowLimit);

/// <summary>A report with its data, ready to be rendered.</summary>
/// <param name="Template">The template.</param>
/// <param name="Culture">The language.</param>
/// <param name="TimeZone">The time zone.</param>
/// <param name="GeneratedAt">The time of the run.</param>
/// <param name="Parameters">The value of each parameter as it was used.</param>
/// <param name="Texts">The parameters as text, for the reader.</param>
/// <param name="Range">The first time range.</param>
/// <param name="SiteName">The site.</param>
/// <param name="TableRows">The most rows a table shows.</param>
/// <param name="Data">The data sets by key.</param>
/// <param name="Keys">The key of the data set of each binding.</param>
internal sealed record ReportData(ReportTemplate Template, string Culture, string TimeZone, DateTimeOffset GeneratedAt, IReadOnlyDictionary<string, JsonElement> Parameters,
    IReadOnlyDictionary<string, string> Texts, (DateTimeOffset From, DateTimeOffset To)? Range, string SiteName, int TableRows, IReadOnlyDictionary<string, DataSet> Data, BindingKeys Keys)
{
    /// <summary>Gets what the reader must know about the data, each once.</summary>
    public IReadOnlyList<string> Notes => [.. Data.Values.SelectMany(d => d.Notes ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>Gets the same with what the blocks say, for a file without blocks.</summary>
    public IReadOnlyList<string> AllNotes => [.. Notes, .. Data.Values.SelectMany(d => d.BlockNotes ?? []).Select(n => n.Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public DataSet Of(DataBinding binding) => Data[Keys.Of(binding, previous: false)];

    public DataSet PreviousOf(DataBinding binding) => Data[Keys.Of(binding, previous: true)];
}
