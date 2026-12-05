using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Watchpoint.Configuration.Contracts;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>
/// Reading and writing tables as CSV (UTF-8 with BOM, RFC 4180 quoting; <c>;</c> or <c>,</c> detected on read) or XLSX (first
/// worksheet, every cell as text; the key row is hidden). Rows are lists of cell texts.
/// </summary>
internal static class TableFiles
{
    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: true);

    public static byte[] Write(TableFormat format, string sheetName, IReadOnlyList<IReadOnlyList<string>> rows, int hiddenRow) =>
        format == TableFormat.Csv ? WriteCsv(rows, ',') : WriteXlsx(sheetName, rows, hiddenRow);

    /// <summary>Reads the rows, or <see langword="null"/> when the file cannot be read.</summary>
    public static List<string[]>? Read(TableFormat format, ReadOnlyMemory<byte> content)
    {
        try
        {
            return format == TableFormat.Csv ? ReadCsv(content.Span) : ReadXlsx(content);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException or ArgumentException or InvalidOperationException or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException)
        {
            return null;
        }
    }

    public static byte[] WriteCsv(IReadOnlyList<IReadOnlyList<string>> rows, char delimiter)
    {
        var text = new StringBuilder();
        foreach (var row in rows)
        {
            text.AppendJoin(delimiter, row.Select(cell => Quote(cell, delimiter))).Append("\r\n");
        }

        return [.. _utf8.GetPreamble(), .. _utf8.GetBytes(text.ToString())];
    }

    public static List<string[]> ReadCsv(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith(_utf8.GetPreamble()))
        {
            content = content[3..];
        }

        var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content);
        var delimiter = DetectDelimiter(text);
        List<string[]> rows = [];
        List<string> row = [];
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    cell.Append(c);
                }
            }
            else if (c == '"' && cell.Length == 0)
            {
                quoted = true;
            }
            else if (c == delimiter)
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(cell.ToString());
                cell.Clear();
                rows.Add([.. row]);
                row.Clear();
            }
            else
            {
                cell.Append(c);
            }
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add([.. row]);
        }

        return rows;
    }

    /// <summary>The delimiter of the first line: whichever of <c>;</c> and <c>,</c> appears more often outside quotes (<c>,</c> on a tie).</summary>
    public static char DetectDelimiter(string text)
    {
        int semicolons = 0, commas = 0;
        var quoted = false;
        foreach (var c in text)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && c is '\r' or '\n')
            {
                break;
            }
            else if (!quoted && c == ';')
            {
                semicolons++;
            }
            else if (!quoted && c == ',')
            {
                commas++;
            }
        }

        return semicolons > commas ? ';' : ',';
    }

    private static string Quote(string cell, char delimiter) =>
        cell.IndexOfAny([delimiter, '"', '\r', '\n']) >= 0 || (cell.Length > 0 && char.IsWhiteSpace(cell[0]))
            ? "\"" + cell.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : cell;

    private static byte[] WriteXlsx(string sheetName, IReadOnlyList<IReadOnlyList<string>> rows, int hiddenRow)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(SheetName(sheetName));
        for (var r = 0; r < rows.Count; r++)
        {
            for (var c = 0; c < rows[r].Count; c++)
            {
                var cell = sheet.Cell(r + 1, c + 1);
                cell.SetValue(rows[r][c]);
                cell.Style.NumberFormat.Format = "@";
            }
        }

        sheet.Row(1).Style.Font.Bold = true;
        sheet.Row(hiddenRow).Hide();
        sheet.SheetView.FreezeRows(hiddenRow);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static List<string[]> ReadXlsx(ReadOnlyMemory<byte> content)
    {
        using var stream = new MemoryStream(content.ToArray(), writable: false);
        using var workbook = new XLWorkbook(stream);
        var sheet = workbook.Worksheets.First();
        var used = sheet.RangeUsed();
        if (used is null)
        {
            return [];
        }

        var last = used.LastColumn().ColumnNumber();
        List<string[]> rows = [];
        for (var r = 1; r <= used.LastRow().RowNumber(); r++)
        {
            var row = new string[last];
            for (var c = 1; c <= last; c++)
            {
                var value = sheet.Cell(r, c).Value;
                row[c - 1] = value.Type switch
                {
                    XLDataType.Blank => string.Empty,
                    XLDataType.Text => value.GetText(),
                    XLDataType.Boolean => value.GetBoolean() ? "true" : "false",
                    XLDataType.Number => value.GetNumber().ToString(CultureInfo.InvariantCulture),
                    _ => value.ToString(CultureInfo.InvariantCulture),
                };
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>A worksheet name Excel accepts: at most 31 characters, none of <c>: \ / ? * [ ]</c>.</summary>
    private static string SheetName(string name)
    {
        var clean = new string([.. name.Where(c => c is not (':' or '\\' or '/' or '?' or '*' or '[' or ']'))]);
        return clean.Length == 0 ? "Sheet1" : clean[..Math.Min(31, clean.Length)];
    }
}
