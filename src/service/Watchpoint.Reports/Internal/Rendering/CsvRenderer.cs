using System.Globalization;
using System.IO.Compression;
using System.Text;
using NodaTime;
using Watchpoint.Kernel.Text;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>
/// A report as CSV for other programs (spec RPT §6.4): RFC 4180, UTF-8 with a byte order mark, numbers with a point, durations in seconds,
/// shares from 0 to 1, times in ISO 8601 with the offset of the report's time zone. Written row by row.
/// </summary>
internal sealed class CsvRenderer(ReportTexts texts)
{
    /// <summary>Writes the report.</summary>
    /// <param name="report">The report.</param>
    /// <param name="output">Where to.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>csv</c> for one data set, <c>zip</c> for several.</returns>
    public async Task<string> WriteAsync(ReportData report, Stream output, CancellationToken ct)
    {
        var format = new ValueFormatter(report.Culture, report.TimeZone, texts.For(report.Culture));
        var sheets = DataSheets.Of(report, format);
        if (sheets.Count == 1)
        {
            await WriteAsync(sheets[0], format, output, ct).ConfigureAwait(false);
            return "csv";
        }

        var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
        await using (zip.ConfigureAwait(false))
        {
            foreach (var (sheet, number) in sheets.Select((s, i) => (s, i + 1)))
            {
                var entry = await zip.CreateEntry($"{number:00}-{FileNames.Safe(sheet.Name)}.csv").OpenAsync(ct).ConfigureAwait(false);
                await using (entry.ConfigureAwait(false))
                {
                    await WriteAsync(sheet, format, entry, ct).ConfigureAwait(false);
                }
            }
        }

        return "zip";
    }

    /// <summary>A value as a field.</summary>
    internal static string Field(object? value, DataType type, ValueFormatter format) => value switch
    {
        null => string.Empty,
        string text => CsvText.Field(type == DataType.Term ? format.Texts.Term(text) : text),
        bool yes => yes ? "true" : "false",
        DateTimeOffset time => Instant.FromDateTimeOffset(time).InZone(format.Zone).ToDateTimeOffset().ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
        double number => Math.Round(number, 6).ToString(CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException($"No CSV form for {value.GetType().Name}."),
    };

    private static async Task WriteAsync(DataSheet sheet, ValueFormatter format, Stream output, CancellationToken ct)
    {
        var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true) { NewLine = "\r\n" };
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteLineAsync(string.Join(',', sheet.Headings.Select(CsvText.Field))).ConfigureAwait(false);
            foreach (var row in sheet.Data.Rows)
            {
                ct.ThrowIfCancellationRequested();
                await writer.WriteLineAsync(string.Join(',', row.Select((v, i) => Field(v, sheet.Data.Columns[i].Type, format)))).ConfigureAwait(false);
            }

            if (sheet.Data.Truncated)
            {
                await writer.WriteLineAsync(CsvText.Field(format.Texts.Of("reports.truncated", ("rows", format.Number(sheet.Data.Rows.Count, DataType.WholeNumber))))).ConfigureAwait(false);
            }
        }
    }
}
