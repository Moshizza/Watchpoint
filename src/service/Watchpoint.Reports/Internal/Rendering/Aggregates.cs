using System.Globalization;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>One number from the rows of a column.</summary>
internal static class Aggregates
{
    public static double? Of(DataSet data, string column, Aggregate aggregate)
    {
        var at = data.IndexOf(column);
        var values = data.Rows.Select(r => r[at]).OfType<object>().Select(v => Convert.ToDouble(v, CultureInfo.InvariantCulture)).ToList();
        if (values.Count == 0)
        {
            // A number of things is nothing when there is no row, not unknown.
            return aggregate == Aggregate.Sum && data.Columns[at].Type == DataType.WholeNumber ? 0 : null;
        }

        return aggregate switch
        {
            Aggregate.Sum => values.Sum(),
            Aggregate.Average => values.Average(),
            Aggregate.Min => values.Min(),
            Aggregate.Max => values.Max(),
            _ => values[0],
        };
    }
}
