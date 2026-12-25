using ClosedXML.Excel;
using NodaTime;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>
/// A report as a workbook (spec RPT §6.4): a sheet with the parameters, one per data set. Numbers, times and durations are values with a format;
/// text is always text, so that nothing from users or devices becomes a formula. Sheets run right to left in Arabic.
/// </summary>
internal sealed class XlsxRenderer(ReportTexts texts)
{
    /// <summary>The most values of a workbook, which is held in memory: later rows are left out and it says so.</summary>
    public const int MaxCells = 250_000;

    /// <summary>The longest text Excel can hold in a cell.</summary>
    private const int MaxText = 32_767;

    public void Write(ReportData report, Stream output, CancellationToken ct)
    {
        var format = new ValueFormatter(report.Culture, report.TimeZone, texts.For(report.Culture));
        using var workbook = new XLWorkbook();
        workbook.RightToLeft = format.RightToLeft;
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        Parameters(workbook.AddWorksheet(FileNames.Sheet(format.Texts.Of("reports.parameters"), names)), report, format);
        var left = MaxCells;
        foreach (var data in DataSheets.Of(report, format))
        {
            left -= Data(workbook.AddWorksheet(FileNames.Sheet(data.Name, names)), data, format, left, ct);
        }

        ct.ThrowIfCancellationRequested();
        workbook.SaveAs(output);
    }

    private static void Parameters(IXLWorksheet sheet, ReportData report, ValueFormatter format)
    {
        sheet.RightToLeft = format.RightToLeft;
        List<(string Name, string Value)> rows =
        [
            (format.Texts.Of("reports.report"), report.Template.Name.Resolve(format.Culture)), (format.Texts.Of("reports.site"), report.SiteName),
            .. report.Template.Parameters.Select(p => (p.Label.Resolve(format.Culture), report.Texts.GetValueOrDefault(p.Name) ?? string.Empty)).Where(p => p.Item2.Length > 0),
            (format.Texts.Of("reports.generatedAt"), format.Time(report.GeneratedAt)), (format.Texts.Of("reports.timeZone"), report.TimeZone),
        ];
        for (var i = 0; i < rows.Count; i++)
        {
            Text(sheet.Cell(i + 1, 1), rows[i].Name);
            sheet.Cell(i + 1, 1).Style.Font.Bold = true;
            Text(sheet.Cell(i + 1, 2), rows[i].Value);
        }

        for (var i = 0; i < report.AllNotes.Count; i++)
        {
            Text(sheet.Cell(rows.Count + 2 + i, 1), format.Texts.Of(report.AllNotes[i]));
        }

        sheet.Column(1).Width = 28;
        sheet.Column(2).Width = 60;
    }

    /// <summary>Writes a sheet.</summary>
    /// <returns>The number of values written.</returns>
    private static int Data(IXLWorksheet sheet, DataSheet data, ValueFormatter format, int most, CancellationToken ct)
    {
        sheet.RightToLeft = format.RightToLeft;
        var columns = data.Data.Columns;
        for (var c = 0; c < columns.Count; c++)
        {
            Text(sheet.Cell(1, c + 1), data.Headings[c]);
            var column = sheet.Column(c + 1);
            column.Width = Math.Max(columns[c].Type is DataType.Time ? 20 : columns[c].Type is DataType.Text or DataType.Term ? 28 : 14, Math.Min(40, data.Headings[c].Length + 4));
            if (NumberFormat(columns[c].Type) is { } number)
            {
                column.Style.NumberFormat.Format = number;
            }
        }

        var header = sheet.Row(1);
        header.Style.Font.Bold = true;
        header.Style.NumberFormat.Format = "@";
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#e3e3e3");
        sheet.SheetView.FreezeRows(1);
        var rows = Math.Min(data.Data.Rows.Count, Math.Max(0, most) / Math.Max(1, columns.Count));
        for (var r = 0; r < rows; r++)
        {
            if (r % 1000 == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            for (var c = 0; c < columns.Count; c++)
            {
                Value(sheet.Cell(r + 2, c + 1), data.Data.Rows[r][c], columns[c].Type, format);
            }
        }

        if (rows > 0)
        {
            sheet.Range(1, 1, rows + 1, columns.Count).SetAutoFilter();
        }

        if (rows < data.Data.Rows.Count || data.Data.Truncated)
        {
            Text(sheet.Cell(rows + 3, 1), format.Texts.Of("reports.truncated", ("rows", format.Number(rows, DataType.WholeNumber))));
        }

        return rows * columns.Count;
    }

    private static void Value(IXLCell cell, object? value, DataType type, ValueFormatter format)
    {
        switch (value)
        {
            case null:
                break;
            case string text:
                Text(cell, type == DataType.Term ? format.Texts.Term(text) : text);
                break;
            case bool:
                Text(cell, format.Format(value, type));
                break;
            case DateTimeOffset time:
                cell.Value = Instant.FromDateTimeOffset(time).InZone(format.Zone).ToDateTimeUnspecified();
                break;
            default:
                var number = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
                cell.Value = type == DataType.Duration ? number / 86_400 : number;
                break;
        }
    }

    /// <summary>The one place where text goes into a workbook: as text, whatever it begins with, without the characters its XML cannot hold.</summary>
    private static void Text(IXLCell cell, string text)
    {
        cell.Style.NumberFormat.Format = "@";

        // ClosedXML takes an apostrophe at the start as the mark of a text and drops it: one more keeps it.
        cell.SetValue((text.StartsWith('\'') ? "'" : string.Empty) + new string([.. text.Take(MaxText).Select(c => c is < ' ' and not ('\n' or '\t') or '\ufffe' or '\uffff' ? '\ufffd' : c)]));
    }

    private static string? NumberFormat(DataType type) => type switch
    {
        DataType.WholeNumber => "#,##0",
        DataType.Number => "#,##0.##",
        DataType.Percent => "0.0%",
        DataType.Duration => "[h]:mm:ss",
        DataType.Time => "yyyy-mm-dd hh:mm:ss",
        DataType.Date => "yyyy-mm-dd",
        _ => null,
    };
}
