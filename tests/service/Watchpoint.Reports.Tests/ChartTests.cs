using System.Xml.Linq;
using Shouldly;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Rendering;
using Xunit;

namespace Watchpoint.Reports.Tests;

/// <summary>The drawings (spec RPT §6.2).</summary>
public sealed class ChartTests
{
    private static readonly DateTimeOffset[] _days = [.. Enumerable.Range(17, 7).Select(d => new DateTimeOffset(2026, 12, d - 1, 23, 0, 0, TimeSpan.Zero))];

    private static ValueFormatter Format(string culture = "en") => new(culture, "Europe/Paris", new ReportTexts().For(culture));

    private static ChartBlock Block(ChartKind kind, string x, string[] series, string? splitBy = null) => new("c", R.Data(), kind, x, series, splitBy);

    /// <summary>A week by band without alarms on the third day, and one band that never comes first.</summary>
    private static DataSet Week() => new(R.Columns,
        [.. _days.SelectMany((day, i) => i == 2 ? [] : new object?[][]
        {
            [day, null, "alarms.bands.low", 12L + (i * 3), 8L + i, 95.5 + (i * 40)], [day, null, "alarms.bands.critical", 2L + (i % 3), 1L, 20.0 + i], [day, null, "alarms.bands.high", 5L + (i % 2 * 4), 4L, 61.0],
        })], Periods: _days);

    private static DataSet Sources(int count) => new(R.Columns,
        [.. Enumerable.Range(0, count).Select(i => new object?[] { null, i == 1 ? "بوابة المرآب <b>" : "Door " + (i + 1) + (i == 0 ? " of the long corridor to the northern warehouse" : string.Empty), null, 90L - (i * 7), 40L - i, 30.0 * i })]);

    private static string Draw(ChartBlock block, DataSet data, string culture = "en")
    {
        var format = Format(culture);
        var svg = SvgChartRenderer.Render(ChartModel.Of(block, data, c => format.Texts.Of("reports.columns." + c), format), "c1", "Alarms & more", format);
        var root = XDocument.Parse(svg).Root!;
        root.Element(root.Name.Namespace + "title")!.Value.ShouldBe("Alarms & more");
        root.Element(root.Name.Namespace + "desc")!.Value.ShouldNotBeEmpty();
        root.Attribute("role")!.Value.ShouldBe("img");
        svg.ShouldNotContain("NaN");
        return svg;
    }

    [Theory]
    [InlineData("stacked-days", ChartKind.StackedBar, "period", "raised", "band", "en")]
    [InlineData("stacked-days-ar", ChartKind.StackedBar, "period", "raised", "band", "ar")]
    [InlineData("bar-days", ChartKind.Bar, "period", "raised,closed", null, "fr")]
    [InlineData("line-days", ChartKind.Line, "period", "acknowledgeMean", "band", "en")]
    [InlineData("area-days", ChartKind.Area, "period", "acknowledgeMean", null, "en")]
    [InlineData("heatmap-days", ChartKind.Heatmap, "period", "raised", "band", "en")]
    [InlineData("heatmap-days-ar", ChartKind.Heatmap, "period", "raised", "band", "ar")]
    [InlineData("bar-sources", ChartKind.Bar, "source", "raised", null, "en")]
    [InlineData("bar-sources-ar", ChartKind.Bar, "source", "raised,closed", null, "ar")]
    [InlineData("pie-sources", ChartKind.Pie, "source", "raised", null, "en")]
    [InlineData("pie-sources-ar", ChartKind.Pie, "source", "raised", null, "ar")]
    public void RPT_U_016_Charts_are_drawn_as_the_reference(string name, ChartKind kind, string x, string series, string? splitBy, string culture) =>
        R.Golden(name + ".svg", Draw(Block(kind, x, series.Split(','), splitBy), x == "period" ? Week() : Sources(9), culture));

    [Fact]
    public void RPT_U_016_A_period_without_rows_is_shown_and_a_series_keeps_its_place_and_colour()
    {
        var model = ChartModel.Of(Block(ChartKind.StackedBar, "period", ["raised"], "band"), Week(), c => c, Format());
        model.Categories.Count.ShouldBe(7);
        model.Axis[0].ShouldBe("17 Dec");
        model.Series.Select(s => (s.Name, s.Colour)).ShouldBe([("Critical", 0), ("High", 1), ("Low", 2)]);
        model.Series.ShouldAllBe(s => s.Values[2] == null);

        // Without critical alarms the others keep their colours.
        var data = Week();
        var less = data with { Rows = [.. data.Rows.Where(r => !Equals(r[2], "alarms.bands.critical"))] };
        ChartModel.Of(Block(ChartKind.StackedBar, "period", ["raised"], "band"), less, c => c, Format()).Series.Select(s => (s.Name, s.Colour)).ShouldBe([("High", 1), ("Low", 2)]);

        // The same day in several rows: numbers are added, times averaged.
        ChartModel.Of(Block(ChartKind.Bar, "period", ["raised"]), data, c => c, Format()).Series[0].Values[0].ShouldBe(12 + 2 + 5);
        ChartModel.Of(Block(ChartKind.Bar, "period", ["acknowledgeMean"]), data, c => c, Format()).Series[0].Values[0]!.Value.ShouldBe((95.5 + 20 + 61) / 3, 0.001);
    }

    [Fact]
    public void RPT_U_082_A_value_with_a_colour_of_its_own_has_it_as_a_series_and_as_a_slice()
    {
        var week = Week();
        var bands = week with { Columns = [.. week.Columns.Select(c => c.Name == "band" ? c with { Colours = new Dictionary<string, string> { ["alarms.bands.critical"] = "#123456" } } : c)] };
        ChartModel.Of(Block(ChartKind.StackedBar, "period", ["raised"], "band"), bands, c => c, Format()).Series.Select(s => s.Own).ShouldBe(["#123456", null, null]);

        var stack = Draw(Block(ChartKind.StackedBar, "period", ["raised"], "band"), bands, "en");
        (stack.Contains("#123456", StringComparison.Ordinal), stack.Contains("#257de0", StringComparison.Ordinal), stack.Contains("#f47230", StringComparison.Ordinal)).ShouldBe((true, false, true));
        var pie = Draw(Block(ChartKind.Pie, "band", ["raised"]), bands, "en");
        (pie.Contains("#123456", StringComparison.Ordinal), pie.Contains("#257de0", StringComparison.Ordinal)).ShouldBe((true, false));
    }

    [Fact]
    public void RPT_U_016_What_does_not_fit_is_folded_or_said()
    {
        var pie = ChartModel.Of(Block(ChartKind.Pie, "source", ["raised"]), Sources(9), c => c, Format());
        pie.Categories.Count.ShouldBe(ChartModel.MaxSlices);
        pie.Categories[^1].ShouldBe("Other");
        pie.Series[0].Values.Sum().ShouldBe(Sources(9).Rows.Sum(r => (long)r[3]!));

        var many = new DataSet(R.Columns, [.. Enumerable.Range(0, 40).Select(i => new object?[] { null, "Door " + i, null, 1L, 1L, null })]);
        var bars = ChartModel.Of(Block(ChartKind.Bar, "source", ["raised"]), many, c => c, Format());
        (bars.Categories.Count, bars.Hidden).ShouldBe((ChartModel.MaxCategories, 10));

        var split = many with { Rows = [.. many.Rows.Select((r, i) => new object?[] { _days[0], r[1], null, 1L + i, 1L, null })] };
        var stack = ChartModel.Of(Block(ChartKind.StackedBar, "period", ["raised"], "source"), split, c => c, Format());
        stack.Series.Count.ShouldBe(ChartModel.MaxSeries);
        stack.Series[^1].Name.ShouldBe("Other");
        stack.Series.Sum(s => s.Values[0]).ShouldBe(Enumerable.Range(1, 40).Sum());

        ChartModel.Of(Block(ChartKind.Bar, "source", ["raised"]), new DataSet(R.Columns, []), c => c, Format()).Empty.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0, 0, DataType.WholeNumber, 1, 1)]
    [InlineData(0, 3, DataType.WholeNumber, 1, 3)]
    [InlineData(0, 47, DataType.WholeNumber, 10, 50)]
    [InlineData(0, 500, DataType.Duration, 120, 600)]
    [InlineData(0, 5_000_000, DataType.Duration, 864_000 * 2, 864_000 * 6)]
    [InlineData(0, 0.8, DataType.Percent, 0.2, 0.8)]
    public void RPT_U_016_Axes_have_round_steps(double min, double max, DataType type, double step, double high)
    {
        var scale = SvgChartRenderer.Scale(min, max, type);
        scale.Step.ShouldBe(step, 1e-9);
        scale.High.ShouldBe(high, 1e-6);
        scale.Low.ShouldBe(0);
    }
}
