using System.Globalization;
using System.Text;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>
/// Draws charts as SVG without scripts (spec RPT §6.2). The same data gives the same drawing. Categories that are names are rows with bars from
/// the reading side; times run in the reading direction. In a right-to-left report the drawing is mirrored.
/// </summary>
internal static class SvgChartRenderer
{
    private const double Width = 720;
    private const double Plot = 200;
    private const double CharWidth = 6.3;
    private const string Ink = "#191919";
    private const string Muted = "#666666";
    private const string Grid = "#e3e3e3";

    // Adjacent hues stay apart for readers who do not see all colours; four are light, so each chart also has labels, a legend and its numbers.
    private static readonly string[] _palette = ["#257de0", "#f47230", "#00b894", "#f2a600", "#ee7fac", "#008a17", "#6a4ce2", "#ec4647"];
    private static readonly string[] _ramp = ["#cce3fd", "#9dc8f7", "#6aabf1", "#338ced", "#2370cd", "#1757ac", "#0e3d7e"];
    private static readonly double[] _factors = [1, 2, 5, 10];
    private static readonly double[] _seconds = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10_800, 21_600, 43_200, 86_400];

    public static string Render(ChartModel chart, string id, string title, ValueFormatter format)
    {
        var canvas = new Canvas(format.RightToLeft);
        var height = chart.Kind switch
        {
            ChartKind.Pie => Pie(canvas, chart, format),
            ChartKind.Heatmap => Heatmap(canvas, chart, format),
            ChartKind.Bar or ChartKind.StackedBar when !chart.OverTime => Rows(canvas, chart, format),
            _ => Columns(canvas, chart, format),
        };
        var description = string.Join(", ", chart.Series.Take(ChartModel.MaxHeatRows).Select(s => s.Name));
        return $"""<svg viewBox="0 0 {N(Width)} {N(height)}" role="img" aria-labelledby="{id}-t {id}-d" direction="{(format.RightToLeft ? "rtl" : "ltr")}" xmlns="http://www.w3.org/2000/svg"><title id="{id}-t">{Html.Encode(title)}</title><desc id="{id}-d">{Html.Encode(description)}</desc>{canvas}</svg>""";
    }

    /// <summary>The steps of an axis from its lowest to its highest value: about five round ones.</summary>
    internal static (double Low, double High, double Step) Scale(double min, double max, DataType type)
    {
        (min, max) = (Math.Min(0, min), Math.Max(0, max));
        if (max - min <= 0)
        {
            max = 1;
        }

        var rough = (max - min) / 5;
        double step;
        if (type == DataType.Duration && rough <= 86_400)
        {
            step = _seconds.First(s => s >= rough);
        }
        else
        {
            var unit = type == DataType.Duration ? 86_400 : 1;
            var power = Math.Pow(10, Math.Floor(Math.Log10(rough / unit)));
            step = _factors.Select(f => f * power * unit).First(s => s >= rough * 0.999_999);
            step = type == DataType.WholeNumber ? Math.Max(1, step) : step;
        }

        return (Math.Floor(min / step) * step, Math.Ceiling((max / step) - 1e-9) * step, step);
    }

    private static double Columns(Canvas canvas, ChartModel chart, ValueFormatter format)
    {
        var top = Legend(canvas, chart) + 14;
        var stacked = chart.Kind == ChartKind.StackedBar;
        var (low, high, step) = Scale(
            stacked ? 0 : chart.Series.SelectMany(s => s.Values).Min() ?? 0,
            stacked ? Enumerable.Range(0, chart.Categories.Count).Max(i => chart.Series.Sum(s => Math.Max(0, s.Values[i] ?? 0))) : chart.Series.SelectMany(s => s.Values).Max() ?? 0, chart.ValueType);
        var ticks = Ticks(low, high, step);
        var left = (ticks.Max(t => format.Number(t, chart.ValueType).Length) * CharWidth) + 10;
        double Y(double value) => top + (Plot * (1 - ((value - low) / (high - low))));
        foreach (var tick in ticks)
        {
            canvas.Line(left, Y(tick), Width, Y(tick), tick == 0 ? Muted : Grid);
            canvas.Text(left - 6, Y(tick) + 4, format.Number(tick, chart.ValueType), "end", Muted);
        }

        var band = (Width - left) / chart.Categories.Count;
        var every = (int)Math.Ceiling(((chart.Axis.Max(a => a.Length) * CharWidth) + 10) / band);
        for (var i = 0; i < chart.Categories.Count; i += every)
        {
            canvas.Text(left + (band * (i + 0.5)), top + Plot + 16, chart.Axis[i], "middle", Muted);
        }

        if (chart.Kind is ChartKind.Line or ChartKind.Area)
        {
            foreach (var series in chart.Series)
            {
                foreach (var run in Runs(series.Values))
                {
                    var points = run.Select(i => (X: left + (band * (i + 0.5)), Y: Y(series.Values[i]!.Value))).ToList();
                    if (chart.Kind == ChartKind.Area)
                    {
                        canvas.Shape([(points[0].X, Y(0)), .. points, (points[^1].X, Y(0))], Colour(series), 0.1);
                    }

                    canvas.Path(points, Colour(series));
                    canvas.Dot(points[^1].X, points[^1].Y, Colour(series));
                }

                for (var i = 0; i < series.Values.Length; i++)
                {
                    if (series.Values[i] is { } value)
                    {
                        canvas.Hint(left + (band * i), top, band, Plot, Hint(chart, i, format, series, value));
                    }
                }
            }

            return top + Plot + 24;
        }

        var bars = stacked ? 1 : chart.Series.Count;
        var thick = Math.Clamp((band - (band > 8 ? 4 : 1)) / bars, 0.8, 24);
        for (var i = 0; i < chart.Categories.Count; i++)
        {
            var start = left + (band * (i + 0.5)) - (thick * bars / 2);
            var level = 0d;
            var last = chart.Series.Select((s, at) => (s, at)).LastOrDefault(s => s.s.Values[i] is > 0).at;
            for (var s = 0; s < chart.Series.Count; s++)
            {
                if (chart.Series[s].Values[i] is not { } value || value == 0)
                {
                    continue;
                }

                var hint = Hint(chart, i, format, chart.Series[s], value);
                if (stacked)
                {
                    var (from, to) = (Y(level), Y(level + value));
                    canvas.Column(start, from - (level > 0 && from - to > 3 ? 2 : 0), thick, to, s == last, Colour(chart.Series[s]), hint);
                    level += value;
                }
                else
                {
                    canvas.Column(start + (thick * s), Y(0), Math.Max(0.8, thick - (bars > 1 && thick > 4 ? 2 : 0)), Y(value), true, Colour(chart.Series[s]), hint);
                }
            }
        }

        return top + Plot + 24;
    }

    private static double Rows(Canvas canvas, ChartModel chart, ValueFormatter format)
    {
        var top = Legend(canvas, chart);
        var stacked = chart.Kind == ChartKind.StackedBar;
        var labels = chart.Categories.Select(c => Short(c, 34)).ToList();
        var left = Math.Min(230, (labels.Max(l => l.Length) * CharWidth) + 10);
        var totals = chart.Categories.Select((_, i) => stacked ? chart.Series.Sum(s => Math.Max(0, s.Values[i] ?? 0)) : chart.Series.Max(s => s.Values[i] ?? 0)).ToList();
        var room = (totals.Max(t => format.Number(t, chart.ValueType).Length) * CharWidth) + 12;
        var most = Math.Max(totals.Max(), double.Epsilon);
        double Length(double value) => Math.Max(0, value) / most * (Width - left - room);
        var bars = stacked ? 1 : chart.Series.Count;
        const double Thick = 14;
        var row = (Thick * bars) + 8;
        for (var i = 0; i < chart.Categories.Count; i++)
        {
            var y = top + (row * i) + 4;
            canvas.Text(left - 8, y + (Thick * bars / 2) + 4, Isolated(labels[i]), "end", Ink, labels[i] == chart.Categories[i] ? null : chart.Categories[i]);
            var level = 0d;
            var last = chart.Series.Select((s, at) => (s, at)).LastOrDefault(s => s.s.Values[i] is > 0).at;
            for (var s = 0; s < chart.Series.Count; s++)
            {
                if (chart.Series[s].Values[i] is not { } value)
                {
                    continue;
                }

                var hint = Hint(chart, i, format, chart.Series[s], value);
                if (stacked)
                {
                    var (from, to) = (Length(level), Length(level + value));
                    canvas.Row(left + from + (level > 0 && to - from > 3 ? 2 : 0), y, left + to, Thick, s == last, Colour(chart.Series[s]), hint);
                    level += value;
                }
                else
                {
                    var at = y + (Thick * s);
                    canvas.Row(left, at, left + Length(value), Thick - (bars > 1 ? 2 : 0), true, Colour(chart.Series[s]), hint);
                    canvas.Text(left + Length(value) + 6, at + 11, format.Number(value, chart.ValueType), "start", Ink);
                }
            }

            if (stacked)
            {
                canvas.Text(left + Length(level) + 6, y + 11, format.Number(level, chart.ValueType), "start", Ink);
            }
        }

        canvas.Line(left, top, left, top + (row * chart.Categories.Count), Muted);
        return top + (row * chart.Categories.Count) + 4;
    }

    private static double Pie(Canvas canvas, ChartModel chart, ValueFormatter format)
    {
        const double Radius = 88;
        const double Hole = 52;
        var values = chart.Series[0].Values.Select(v => Math.Max(0, v ?? 0)).ToList();
        var total = values.Sum();
        var (cx, cy) = (Radius + 4, Radius + 4);
        var angle = -Math.PI / 2;
        for (var i = 0; i < values.Count; i++)
        {
            var colour = chart.CategoryColours.GetValueOrDefault(chart.Categories[i], _palette[i]);
            var share = total > 0 ? values[i] / total : 0;
            var hint = $"{chart.Categories[i]}: {format.Number(values[i], chart.ValueType)} ({format.Number(share, DataType.Percent)})";
            if (share > 0)
            {
                canvas.Slice(cx, cy, Radius, Hole, angle, angle + (Math.Min(share, 0.999_999) * 2 * Math.PI), colour, hint);
                angle += share * 2 * Math.PI;
            }

            var y = 24 + (24 * i);
            canvas.Swatch((2 * Radius) + 32, y - 9, colour);
            canvas.Text((2 * Radius) + 50, y, Isolated(Short(chart.Categories[i], 40)), "start", Ink);
            canvas.Text(Width - 90, y, format.Number(values[i], chart.ValueType), "end", Ink);
            canvas.Text(Width - 20, y, format.Number(share, DataType.Percent), "end", Muted);
        }

        return Math.Max(2 * (Radius + 4), 24 * (values.Count + 1));
    }

    private static double Heatmap(Canvas canvas, ChartModel chart, ValueFormatter format)
    {
        const double Row = 24;
        var labels = chart.Series.Select(s => Short(s.Name, 30)).ToList();
        var left = Math.Min(210, (labels.Max(l => l.Length) * CharWidth) + 10);
        var band = (Width - left) / chart.Categories.Count;
        var most = chart.Series.Max(s => s.Values.Max() ?? 0);
        int Level(double value) => most <= 0 ? 0 : Math.Clamp((int)(value / most * _ramp.Length), 0, _ramp.Length - 1);
        for (var s = 0; s < chart.Series.Count; s++)
        {
            canvas.Text(left - 8, (Row * s) + 16, Isolated(labels[s]), "end", Ink, labels[s] == chart.Series[s].Name ? null : chart.Series[s].Name);
            for (var i = 0; i < chart.Categories.Count; i++)
            {
                if (chart.Series[s].Values[i] is not { } value)
                {
                    continue;
                }

                var gap = band > 6 ? 2 : 0;
                canvas.Cell(left + (band * i), Row * s, band - gap, Row - 2, _ramp[Level(value)], Hint(chart, i, format, chart.Series[s], value));
                var text = format.Number(value, chart.ValueType);
                if ((text.Length * CharWidth) + 8 < band)
                {
                    canvas.Text(left + (band * i) + ((band - gap) / 2), (Row * s) + 15, text, "middle", Level(value) >= 3 ? "#ffffff" : Ink);
                }
            }
        }

        var bottom = (Row * chart.Series.Count) + 14;
        var every = (int)Math.Ceiling(((Math.Min(16, chart.Axis.Max(a => a.Length)) * CharWidth) + 8) / band);
        for (var i = 0; i < chart.Categories.Count; i += every)
        {
            canvas.Text(left + (band * (i + 0.5)), bottom, Isolated(Short(chart.Axis[i], 16)), "middle", Muted);
        }

        canvas.Text(left, bottom + 22, format.Number(0, chart.ValueType), "start", Muted);
        for (var i = 0; i < _ramp.Length; i++)
        {
            canvas.Swatch(left + 28 + (14 * i), bottom + 13, _ramp[i]);
        }

        canvas.Text(left + 34 + (14 * _ramp.Length), bottom + 22, format.Number(most, chart.ValueType), "start", Muted);
        return bottom + 30;
    }

    private static double Legend(Canvas canvas, ChartModel chart)
    {
        if (chart.Series.Count < 2)
        {
            return 0;
        }

        var (x, y) = (0d, 12d);
        foreach (var series in chart.Series)
        {
            var name = Short(series.Name, 40);
            var width = (name.Length * CharWidth) + 34;
            if (x + width > Width && x > 0)
            {
                (x, y) = (0, y + 18);
            }

            canvas.Swatch(x, y - 9, Colour(series));
            canvas.Text(x + 16, y, Isolated(name), "start", Ink);
            x += width;
        }

        return y + 10;
    }

    private static string Hint(ChartModel chart, int category, ValueFormatter format, ChartSeries series, double value) =>
        $"{chart.Categories[category]}{(chart.Series.Count > 1 ? " · " + series.Name : string.Empty)}: {format.Number(value, chart.ValueType)}";

    private static string Colour(ChartSeries series) => series.Own ?? _palette[series.Colour % _palette.Length];

    private static List<double> Ticks(double low, double high, double step) => [.. Enumerable.Range(0, (int)Math.Round((high - low) / step) + 1).Select(i => Math.Round(low + (i * step), 9))];

    private static IEnumerable<List<int>> Runs(double?[] values)
    {
        List<int> run = [];
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] is not null)
            {
                run.Add(i);
            }
            else if (run.Count > 0)
            {
                yield return run;
                run = [];
            }
        }

        if (run.Count > 0)
        {
            yield return run;
        }
    }

    private static string Short(string text, int most) => new StringInfo(text) is { } info && info.LengthInTextElements > most ? info.SubstringByTextElements(0, most - 1) + "…" : text;

    /// <summary>A name in its own direction: an English one keeps its order in an Arabic drawing.</summary>
    private static string Isolated(string text) => "\u2068" + text + "\u2069";

    private static string N(double value) => Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Collects shapes; positions are given from the reading side and mirrored here.</summary>
    private sealed class Canvas(bool mirrored)
    {
        private readonly StringBuilder _svg = new();

        public override string ToString() => _svg.ToString();

        public void Line(double x1, double y1, double x2, double y2, string colour) => Add(
            $"""<line x1="{N(X(x1))}" y1="{N(y1)}" x2="{N(X(x2))}" y2="{N(y2)}" stroke="{colour}" stroke-width="1"/>""");

        public void Text(double x, double y, string text, string anchor, string colour, string? full = null) => Add(
            $"""<text x="{N(X(x))}" y="{N(y)}" text-anchor="{anchor}" fill="{colour}" font-size="11">{Html.Encode(text)}{(full is null ? string.Empty : Title(full))}</text>""");

        public void Swatch(double x, double y, string colour) => Cell(x, y, 10, 10, colour, null);

        public void Cell(double x, double y, double width, double height, string colour, string? hint) => Add(
            $"""<rect x="{N(mirrored ? Width - x - width : x)}" y="{N(y)}" width="{N(width)}" height="{N(height)}" rx="2" fill="{colour}">{Title(hint)}</rect>""");

        /// <summary>An invisible area that says what is there.</summary>
        public void Hint(double x, double y, double width, double height, string hint) => Add(
            $"""<rect x="{N(mirrored ? Width - x - width : x)}" y="{N(y)}" width="{N(width)}" height="{N(height)}" fill="transparent">{Title(hint)}</rect>""");

        public void Dot(double x, double y, string colour) => Add($"""<circle cx="{N(X(x))}" cy="{N(y)}" r="4" fill="{colour}" stroke="#ffffff" stroke-width="2"/>""");

        public void Path(IReadOnlyList<(double X, double Y)> points, string colour) => Add(
            $"""<path d="{Points(points)}" fill="none" stroke="{colour}" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/>""");

        public void Shape(IReadOnlyList<(double X, double Y)> points, string colour, double opacity) => Add($"""<path d="{Points(points)}Z" fill="{colour}" fill-opacity="{N(opacity)}"/>""");

        /// <summary>A bar that stands on <paramref name="from"/> and ends, rounded when it is the last, at <paramref name="to"/>.</summary>
        public void Column(double x, double from, double width, double to, bool rounded, string colour, string hint)
        {
            var left = mirrored ? Width - x - width : x;
            var up = to <= from ? 1 : -1;
            var r = rounded ? Math.Min(4, Math.Min(width / 2, Math.Abs(from - to))) : 0;
            Add($"""<path d="M{N(left)} {N(from)}V{N(to + (up * r))}Q{N(left)} {N(to)} {N(left + r)} {N(to)}H{N(left + width - r)}Q{N(left + width)} {N(to)} {N(left + width)} {N(to + (up * r))}V{N(from)}Z" fill="{colour}">{Title(hint)}</path>""");
        }

        /// <summary>A bar that starts at the reading side.</summary>
        public void Row(double from, double y, double to, double height, bool rounded, string colour, string hint)
        {
            var r = rounded ? Math.Min(4, Math.Min(height / 2, Math.Abs(to - from))) : 0;
            var (a, b, tip) = (X(from), X(to), X(to - r));
            Add($"""<path d="M{N(a)} {N(y)}H{N(tip)}Q{N(b)} {N(y)} {N(b)} {N(y + r)}V{N(y + height - r)}Q{N(b)} {N(y + height)} {N(tip)} {N(y + height)}H{N(a)}Z" fill="{colour}">{Title(hint)}</path>""");
        }

        public void Slice(double cx, double cy, double radius, double hole, double from, double to, string colour, string hint)
        {
            var large = to - from > Math.PI ? 1 : 0;
            var (forth, back) = mirrored ? (0, 1) : (1, 0);
            string P(double r, double angle) => $"{N(X(cx + (r * Math.Cos(angle))))} {N(cy + (r * Math.Sin(angle)))}";
            Add($"""<path d="M{P(radius, from)}A{N(radius)} {N(radius)} 0 {large} {forth} {P(radius, to)}L{P(hole, to)}A{N(hole)} {N(hole)} 0 {large} {back} {P(hole, from)}Z" fill="{colour}" stroke="#ffffff" stroke-width="2">{Title(hint)}</path>""");
        }

        private static string Title(string? hint) => hint is null ? string.Empty : $"<title>{Html.Encode(hint)}</title>";

        private string Points(IReadOnlyList<(double X, double Y)> points) => "M" + string.Join("L", points.Select(p => $"{N(X(p.X))} {N(p.Y)}"));

        private double X(double x) => mirrored ? Width - x : x;

        private void Add(string shape) => _svg.Append(shape);
    }
}
