using System.Collections.Frozen;
using System.Globalization;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>A series of a chart: one value per category, <see langword="null"/> where there is none.</summary>
/// <param name="Name">The name.</param>
/// <param name="Colour">The position in the palette: it belongs to the series, not to its rank.</param>
/// <param name="Values">The values.</param>
/// <param name="Own">A colour of its own in place of the one of the palette (<see cref="DataColumn.Colours"/>).</param>
internal sealed record ChartSeries(string Name, int Colour, double?[] Values, string? Own = null);

/// <summary>What a chart shows, ready to be drawn.</summary>
/// <param name="Kind">The kind.</param>
/// <param name="OverTime">Whether the categories are times.</param>
/// <param name="Categories">The full names of the categories.</param>
/// <param name="Axis">Their short names.</param>
/// <param name="Series">The series.</param>
/// <param name="ValueType">The type of the values.</param>
/// <param name="Hidden">How many categories are left out.</param>
internal sealed record ChartModel(ChartKind Kind, bool OverTime, IReadOnlyList<string> Categories, IReadOnlyList<string> Axis, IReadOnlyList<ChartSeries> Series, DataType ValueType, int Hidden)
{
    public const int MaxSeries = 8;
    public const int MaxSlices = 6;
    public const int MaxCategories = 30;
    public const int MaxTimes = 400;
    public const int MaxHeatRows = 24;

    /// <summary>The colours of their own of the categories, by name (<see cref="DataColumn.Colours"/>); a pie shows them.</summary>
    public IReadOnlyDictionary<string, string> CategoryColours { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>Whether there is nothing to draw.</summary>
    public bool Empty => Series.Count == 0 || Categories.Count == 0 || Series.All(s => s.Values.All(v => v is null));

    /// <summary>
    /// Builds a chart from rows. Rows with the same category and series are one mark: numbers of things are added, means and times are averaged.
    /// What does not fit is folded into one "other" series or slice, or left out and said so.
    /// </summary>
    public static ChartModel Of(ChartBlock block, DataSet data, Func<string, string> seriesName, ValueFormatter format)
    {
        var x = data.IndexOf(block.X);
        var overTime = data.Columns[x].Type is DataType.Date or DataType.Time;
        var type = data.Columns[data.IndexOf(block.Series[0])].Type;
        var sum = type == DataType.WholeNumber;
        var none = format.Texts.Of("reports.none");
        string Name(object? value, int column) => format.Format(value, data.Columns[column].Type) is { Length: > 0 } text ? text : none;

        // The categories: every period of the range, or the values in their natural order or that of the rows.
        List<(object? Key, string Name, string Axis)> categories;
        if (overTime)
        {
            var times = (data.Periods ?? []).Concat(data.Rows.Select(r => r[x]).OfType<DateTimeOffset>()).Distinct().Order();
            categories = [.. times.Select(t => ((object?)t, format.Format(t, data.Columns[x].Type), format.Axis(t)))];
        }
        else
        {
            categories = [.. Ordered(data.Rows.Select(r => r[x]), data.Columns[x].Values).Select(v => (v, Name(v, x), Name(v, x))).DistinctBy(c => c.Item2, StringComparer.Ordinal)];
        }

        var hidden = 0;
        var limit = overTime ? MaxTimes : block.Kind == ChartKind.Pie ? int.MaxValue : MaxCategories;
        if (categories.Count > limit)
        {
            hidden = categories.Count - limit;
            categories = overTime ? categories[^limit..] : categories[..limit];
        }

        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < categories.Count; i++)
        {
            index[Id(categories[i].Key, categories[i].Name)] = i;
        }

        string Id(object? key, string name) => overTime ? ((DateTimeOffset?)key)?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? string.Empty : name;

        List<(string Name, int Colour, Cell[] Cells)> series = [];
        if (block.SplitBy is { } splitBy)
        {
            var split = data.IndexOf(splitBy);
            var known = data.Columns[split].Values;
            foreach (var value in Ordered(data.Rows.Select(r => r[split]), known))
            {
                var name = Name(value, split);
                if (series.Any(s => s.Name == name))
                {
                    continue;
                }

                var colour = known is null || value is not string text ? -1 : known.ToList().IndexOf(text);
                series.Add((name, colour < 0 ? (known?.Count ?? 0) + series.Count(s => s.Colour >= (known?.Count ?? 0)) : colour, new Cell[categories.Count]));
            }

            Fill(r => series.FindIndex(s => s.Name == Name(r[split], split)), data.IndexOf(block.Series[0]));
        }
        else
        {
            for (var i = 0; i < block.Series.Count; i++)
            {
                series.Add((seriesName(block.Series[i]), i, new Cell[categories.Count]));
                var at = i;
                Fill(_ => at, data.IndexOf(block.Series[i]));
            }
        }

        void Fill(Func<object?[], int> seriesOf, int column)
        {
            foreach (var row in data.Rows)
            {
                if (row[column] is { } value && index.TryGetValue(Id(row[x], overTime ? string.Empty : Name(row[x], x)), out var category) && seriesOf(row) is >= 0 and var s)
                {
                    series[s].Cells[category].Add(Convert.ToDouble(value, CultureInfo.InvariantCulture));
                }
            }
        }

        var other = format.Texts.Of("reports.other");
        var most = block.Kind == ChartKind.Heatmap ? MaxHeatRows : MaxSeries;
        if (series.Count > most)
        {
            var kept = series.OrderByDescending(s => s.Cells.Sum(c => c.Sum)).Take(most - 1).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            var rest = new Cell[categories.Count];
            foreach (var (_, _, cells) in series.Where(s => !kept.Contains(s.Name)))
            {
                for (var i = 0; i < rest.Length; i++)
                {
                    rest[i].Add(cells[i]);
                }
            }

            series = [.. series.Where(s => kept.Contains(s.Name)).Select((s, i) => (s.Name, i, s.Cells)), (other, most - 1, rest)];
        }

        var names = categories.Select(c => c.Name).ToList();
        var axis = categories.Select(c => c.Axis).ToList();
        var own = block.SplitBy is { } by ? Colours(data.IndexOf(by)) : [];
        var result = series.Select(s => new ChartSeries(s.Name, s.Colour, [.. s.Cells.Select(c => c.Value(sum))], own.GetValueOrDefault(s.Name))).ToList();
        if (block.Kind == ChartKind.Pie && names.Count > MaxSlices)
        {
            var slices = result[0].Values.Select((v, i) => (Name: names[i], Value: v ?? 0)).OrderByDescending(s => s.Value).ToList();
            var shown = slices.Take(MaxSlices - 1).Append((other, slices.Skip(MaxSlices - 1).Sum(s => s.Value))).ToList();
            names = [.. shown.Select(s => s.Item1)];
            axis = names;
            result = [result[0] with { Values = [.. shown.Select(s => (double?)s.Item2)] }];
        }

        return new ChartModel(block.Kind, overTime, names, axis, result, type, hidden) { CategoryColours = Colours(x) };

        Dictionary<string, string> Colours(int column) =>
            data.Columns[column].Colours?.DistinctBy(c => Name(c.Key, column)).ToDictionary(c => Name(c.Key, column), c => c.Value, StringComparer.Ordinal) ?? [];
    }

    private static IEnumerable<object?> Ordered(IEnumerable<object?> values, IReadOnlyList<string>? known)
    {
        var distinct = values.Distinct().ToList();
        return known is null ? distinct : distinct.OrderBy(v => v is string text && known.ToList().IndexOf(text) is >= 0 and var at ? at : int.MaxValue);
    }

    private struct Cell
    {
        private int _count;

        public double Sum { get; private set; }

        public void Add(double value) => (Sum, _count) = (Sum + value, _count + 1);

        public void Add(Cell other) => (Sum, _count) = (Sum + other.Sum, _count + other._count);

        public readonly double? Value(bool sum) => _count == 0 ? null : sum ? Sum : Sum / _count;
    }
}
