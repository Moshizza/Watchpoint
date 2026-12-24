using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;
using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Watchpoint.Events.Contracts;
using Watchpoint.Model.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Events.Internal.Export;

/// <summary>The format of an export.</summary>
internal enum ExportFormat
{
    /// <summary>Comma separated values, UTF-8 with byte order mark.</summary>
    Csv,

    /// <summary>An Excel workbook.</summary>
    Xlsx,
}

/// <summary>Writes the journal to CSV or XLSX (spec EVT §9). Personal data is masked unless the caller may see it.</summary>
internal sealed class EventExporter(IEventJournal journal, ITypeResources? types = null)
{
    private static readonly string[] _headers =
        ["Time (UTC)", "Kind", "Category", "Severity", "Source", "Location", "Title", "Title key", "Payload", "Origin"];

    /// <summary>Exports the events of a query to a stream.</summary>
    /// <param name="query">The query; its range is limited like an ordinary query.</param>
    /// <param name="format">The format.</param>
    /// <param name="output">The stream to write to.</param>
    /// <param name="language">The language of the titles (the exporting user's).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of rows, or an error.</returns>
    public async Task<Result<int>> ExportAsync(Contracts.EventQuery query, ExportFormat format, Stream output, string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(output);
        using var titles = new EventTitles(types, language);
        List<string[]> rows = [];
        string? cursor = null;
        do
        {
            var page = await journal.QueryAsync(query, new PageRequest(PageRequest.MaxLimit, cursor), ct).ConfigureAwait(false);
            if (!page.TryGetValue(out var items, out var error))
            {
                return error;
            }

            foreach (var e in items.Items)
            {
                if (rows.Count >= EventJournalLimits.MaxExportRows)
                {
                    return EventErrors.TooManyRows(EventJournalLimits.MaxExportRows);
                }

                rows.Add(Row(PersonalDataMasker.Apply(e, query.CanViewPersonalData), titles));
            }

            cursor = items.NextCursor;
        }
        while (cursor is not null);

        if (format == ExportFormat.Csv)
        {
            await WriteCsvAsync(rows, output, ct).ConfigureAwait(false);
        }
        else
        {
            WriteXlsx(rows, output);
        }

        return rows.Count;
    }

    private static string[] Row(JournalEvent e, EventTitles titles) =>
    [
        e.ReceivedTime.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        e.Kind,
        e.Category.ToString(),
        e.Severity.ToString(),
        e.Source?.DisplayName ?? string.Empty,
        e.Source is null ? string.Empty : string.Join(" / ", e.Source.LocationNames),
        titles.Of(e),
        e.Title.Key,
        string.Join("; ", e.Payload.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + PayloadJson.Text(p.Value))),
        e.Origin.Type.ToString(),
    ];

    private static async Task WriteCsvAsync(List<string[]> rows, Stream output, CancellationToken ct)
    {
        var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true) { NewLine = "\r\n" };
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteLineAsync(string.Join(',', _headers.Select(Csv))).ConfigureAwait(false);
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                await writer.WriteLineAsync(string.Join(',', row.Select(Csv))).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Quotes a CSV field and neutralises spreadsheet formulas.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The field.</returns>
    internal static string Csv(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }

    private static void WriteXlsx(List<string[]> rows, Stream output)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Events");
        for (var c = 0; c < _headers.Length; c++)
        {
            sheet.Cell(1, c + 1).Value = _headers[c];
            sheet.Cell(1, c + 1).Style.Font.Bold = true;
        }

        for (var r = 0; r < rows.Count; r++)
        {
            for (var c = 0; c < rows[r].Length; c++)
            {
                // Always text: a payload beginning with '=' must not become a formula.
                sheet.Cell(r + 2, c + 1).SetValue(rows[r][c]);
            }
        }

        workbook.SaveAs(output);
    }
}
