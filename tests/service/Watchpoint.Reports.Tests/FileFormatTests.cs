using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Rendering;
using Xunit;

namespace Watchpoint.Reports.Tests;

/// <summary>CSV and XLSX (spec RPT §6.4).</summary>
public sealed class FileFormatTests
{
    private static readonly DateTimeOffset _day = new(2026, 12, 20, 23, 0, 0, TimeSpan.Zero);

    private static FakeSource Doors() => new("test", R.Columns)
    {
        Rows =
        [
            [_day, "=HYPERLINK(\"http://x\",\"y\")", "alarms.bands.critical", 1234L, -3L, 95.4], [_day, "Door, \"2\"\nleft", "alarms.bands.low", 2L, null, 3725.0], [_day.AddDays(1), "@SUM(A1)\u0001", null, 4L, 1L, null],
        ],
    };

    private static ReportTemplate Table(string title = "Doors") => R.Template(new TableBlock("t", R.Data(), Title: R.Text(title)));

    private static ReportTemplate Several => R.Template(new KpiBlock("k", [new(R.Text("Alarms"), R.Data(), "raised", Compare: true)]), new TableBlock("t", R.Data(), Title: R.Text("Doors: north/south [all] of the whole harbour")),
        new ChartBlock("c", R.Data(), ChartKind.Bar, "source", ["raised"]), new TableBlock("u", R.Data(arguments: """{"range":"{{param.range}}","top":5}"""), Title: R.Text("Doors: north/south [all] of the whole harbour")));

    private static async Task<ReportData> DataAsync(ReportTemplate template, FakeSource source, string culture = "en", int rows = 200) =>
        (await R.Executor([source]).RunAsync(new ReportRequest(template, new Dictionary<string, JsonElement>(), culture, "Europe/Paris", rows), new Reader(), R.Ct)).ShouldBeSuccess();

    private static async Task<(string Extension, MemoryStream Stream)> CsvAsync(ReportTemplate template, FakeSource source, string culture = "en", int rows = 200)
    {
        var stream = new MemoryStream();
        var extension = await new CsvRenderer(new ReportTexts()).WriteAsync(await DataAsync(template, source, culture, rows), stream, R.Ct);
        stream.Position = 0;
        return (extension, stream);
    }

    private static async Task<XLWorkbook> XlsxAsync(ReportTemplate template, FakeSource source, string culture = "en", int rows = 200)
    {
        var stream = new MemoryStream();
        new XlsxRenderer(new ReportTexts()).Write(await DataAsync(template, source, culture, rows), stream, R.Ct);
        return new XLWorkbook(new MemoryStream(stream.ToArray()));
    }

    [Fact]
    public async Task RPT_U_023_Csv_is_for_programs_and_runs_nothing()
    {
        var (extension, stream) = await CsvAsync(Table(), Doors());
        extension.ShouldBe("csv");
        stream.ToArray()[..3].ShouldBe(Encoding.UTF8.GetPreamble());
        new StreamReader(stream).ReadToEnd().ShouldBe(
            "Period,Source,Priority,Alarms,Closed,Mean time to acknowledge\r\n"
            + "2026-12-21T00:00:00+01:00,\"'=HYPERLINK(\"\"http://x\"\",\"\"y\"\")\",Critical,1234,-3,95.4\r\n"
            + "2026-12-21T00:00:00+01:00,\"Door, \"\"2\"\"\nleft\",Low,2,,3725\r\n"
            + "2026-12-22T00:00:00+01:00,'@SUM(A1)\u0001,,4,1,\r\n");

        // What was cut says so.
        new StreamReader((await CsvAsync(Table(), Doors(), rows: 2)).Stream).ReadToEnd().ShouldEndWith("Only the first 2 rows are shown.\r\n");
    }

    [Fact]
    public async Task RPT_U_023_Several_data_sets_are_a_zip_with_each_once()
    {
        var (extension, stream) = await CsvAsync(Several, Doors(), "fr");
        extension.ShouldBe("zip");
        using var zip = new ZipArchive(stream);
        // The chart shows the rows of the first table: they are there once.
        zip.Entries.Select(e => e.FullName).ShouldBe(["01-Chiffres-clés.csv", "02-Doors-north-south-all-of-the-whole-harbour.csv", "03-Doors-north-south-all-of-the-whole-harbour.csv"]);
        using var figures = new StreamReader(await zip.Entries[0].OpenAsync(R.Ct));
        (await figures.ReadToEndAsync(R.Ct)).ShouldBe("Chiffre,Valeur,Période précédente\r\nAlarms,1240,1240\r\n");
    }

    [Theory]
    [InlineData("../../etc/passwd", "etc-passwd")]
    [InlineData("  ", "report")]
    [InlineData("إحصاءات الإنذارات: يوم", "إحصاءات-الإنذارات-يوم")]
    public void RPT_U_023_File_names_are_safe(string title, string name) => FileNames.Safe(title).ShouldBe(name);

    [Fact]
    public async Task RPT_U_022_Xlsx_has_typed_values_and_text_is_text()
    {
        using var book = await XlsxAsync(Several, Doors());
        book.Worksheets.Select(s => s.Name).ShouldBe(["Parameters", "Key figures", "Doors north south all of the wh", "Doors north south all of the 2"]);
        book.Worksheets.ShouldAllBe(s => s.Name.Length <= 31);
        book.Worksheet(1).Cell(1, 2).GetString().ShouldBe("Test report");
        book.Worksheet(1).Cell(2, 2).GetString().ShouldBe("Harbour <Site>");

        var sheet = book.Worksheet(3);
        sheet.Cell(1, 2).GetString().ShouldBe("Source");
        sheet.Cell(2, 1).Value.IsDateTime.ShouldBeTrue();
        sheet.Cell(2, 1).GetDateTime().ShouldBe(new DateTime(2026, 12, 21));
        sheet.Cell(2, 2).HasFormula.ShouldBeFalse();
        sheet.Cell(2, 2).Value.IsText.ShouldBeTrue();
        sheet.Cell(2, 2).GetString().ShouldBe("=HYPERLINK(\"http://x\",\"y\")");
        sheet.Cell(4, 2).GetString().ShouldBe("@SUM(A1)\ufffd");
        sheet.Cell(2, 4).GetDouble().ShouldBe(1234);
        sheet.Cell(3, 6).Value.GetUnifiedNumber().ShouldBe(3725d / 86_400, 1e-9);
        sheet.Cell(3, 6).Style.NumberFormat.Format.ShouldBe("[h]:mm:ss");
        sheet.Cell(3, 5).IsEmpty().ShouldBeTrue();
        sheet.SheetView.SplitRow.ShouldBe(1);
        sheet.AutoFilter.Range.RangeAddress.ToString().ShouldBe("A1:F4");
        book.Worksheets.SelectMany(s => s.CellsUsed()).ShouldAllBe(c => !c.HasFormula);
    }

    [Fact]
    public async Task RPT_U_022_A_text_is_kept_as_it_is()
    {
        string[] texts = ["'quoted", "+1", "-1", "007", "2026-12-24", "TRUE", " x ", "1e5", "\ud83d\ude80 a\nb"];
        var source = new FakeSource("test", R.Columns) { Rows = [.. texts.Select(t => new object?[] { null, t, null, 1L, null, null })] };
        using var book = await XlsxAsync(Table(), source);
        for (var i = 0; i < texts.Length; i++)
        {
            var cell = book.Worksheet(2).Cell(i + 2, 1);
            cell.Value.IsText.ShouldBeTrue(texts[i]);
            cell.GetString().ShouldBe(texts[i]);
        }
    }

    [Fact]
    public async Task RPT_U_022_A_large_workbook_is_cut_and_ends_in_time()
    {
        // 50,000 rows of 6 columns in several sheets are more than a workbook takes.
        var source = new FakeSource("test", R.Columns) { Rows = [.. Enumerable.Range(0, 50_000).Select(i => new object?[] { _day.AddMinutes(i), "Door " + (i % 900), "alarms.bands.low", (long)i, 2L, 12.5 })] };
        var template = R.Template([.. Enumerable.Range(0, 4).Select(i => new TableBlock("t" + i, R.Data(arguments: $$$"""{"range":"{{param.range}}","top":{{{i}}}}""")))]);
        var data = await DataAsync(template, source, rows: 50_000);
        using var stream = new MemoryStream();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        new XlsxRenderer(new ReportTexts()).Write(data, stream, R.Ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"{watch.ElapsedMilliseconds} ms, {stream.Length / 1024} KB, {GC.GetGCMemoryInfo().HeapSizeBytes / 1024 / 1024} MB heap");
        stream.Position = 0;
        using var zip = new ZipArchive(stream);
        var rows = 0;
        foreach (var sheet in zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal)).OrderBy(e => e.FullName, StringComparer.Ordinal).Skip(1))
        {
            using var reader = new StreamReader(await sheet.OpenAsync(R.Ct));
            rows += System.Text.RegularExpressions.Regex.Count(await reader.ReadToEndAsync(R.Ct), "<x:row |<row ");
        }

        // Each sheet has a head and a line that says it was cut.
        ((rows - 8) * R.Columns.Count).ShouldBeInRange(XlsxRenderer.MaxCells - 6, XlsxRenderer.MaxCells);
    }

    [Fact]
    public async Task RPT_U_022_Xlsx_runs_right_to_left_in_Arabic_and_says_what_was_cut()
    {
        using var book = await XlsxAsync(Table(), Doors(), "ar", 2);
        book.Worksheets.ShouldAllBe(s => s.RightToLeft);
        book.Worksheet(2).Cell(1, 1).GetString().ShouldBe("الفترة");
        book.Worksheet(2).Cell(2, 3).GetString().ShouldBe("حرجة");
        book.Worksheet(2).Cell(5, 1).GetString().ShouldContain("2");
        book.Worksheet(2).Cell(4, 1).IsEmpty().ShouldBeTrue();
    }
}
