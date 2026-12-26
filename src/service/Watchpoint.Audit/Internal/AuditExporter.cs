using System.Globalization;
using System.Text;
using System.Text.Json;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Audit.Internal;

/// <summary>Streams audit entries as CSV with localised action labels; the export is itself audited as <c>audit.exported</c> (spec AUD §9).</summary>
internal sealed class AuditExporter(AuditQueryService queries, IAuditSink sink) : IAuditExporter
{
    private const int PageSize = 1_000;

    private static readonly string[] _header =
        ["occurredAt", "recordedAt", "chain", "sequence", "action", "actionLabel", "outcome", "severity", "actorKind", "actorId", "actor", "objects", "objectNames", "reason", "correlationId", "details"];

    public async Task<Result<long>> ExportCsvAsync(AuditQuery query, Stream output, string language, AuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(actor);
        var first = await queries.QueryRowsAsync(query, new PageRequest(PageSize), ct).ConfigureAwait(false);
        if (!first.IsSuccess)
        {
            return first.Error;
        }

        await using var writer = new StreamWriter(output, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n" };
        await writer.WriteLineAsync(string.Join(',', _header)).ConfigureAwait(false);
        long count = 0;
        var page = first.Value;
        var reader = actor is { Kind: ActorKind.User, Id: { } user } ? new AuditReader(user, language) : null;
        while (true)
        {
            foreach (var entry in await queries.ToEntriesAsync(page.Rows, reader, language, ct).ConfigureAwait(false))
            {
                await writer.WriteLineAsync(Line(entry)).ConfigureAwait(false);
                count++;
            }

            if (page.NextCursor is null)
            {
                break;
            }

            var next = await queries.QueryRowsAsync(query, new PageRequest(PageSize, page.NextCursor), ct).ConfigureAwait(false);
            if (!next.IsSuccess)
            {
                return next.Error;
            }

            page = next.Value;
        }

        await writer.FlushAsync(ct).ConfigureAwait(false);
        await sink.WriteAsync(
            new AuditRecord(
                new AuditAction("audit.exported"), AuditOutcome.Success, actor, [], null,
                JsonSerializer.SerializeToElement(new { format = "csv", rows = count, from = query.From, to = query.To }), AuditSeverity.Sensitive),
            ct).ConfigureAwait(false);
        return count;
    }

    private static string Line(AuditEntry e) => string.Join(
        ',',
        CsvText.Field(e.OccurredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
        CsvText.Field(e.RecordedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
        CsvText.Field(e.ChainId),
        CsvText.Field(e.Sequence.ToString(CultureInfo.InvariantCulture)),
        CsvText.Field(e.Action.Value),
        CsvText.Field(e.ActionLabel),
        CsvText.Field(e.Outcome.ToString()),
        CsvText.Field(e.Severity.ToString()),
        CsvText.Field(e.Actor.Kind.ToString()),
        CsvText.Field(e.Actor.Id?.ToString("D")),
        CsvText.Field(e.Actor.DisplayName),
        CsvText.Field(string.Join("; ", e.Objects.Select(o => o.Type + ":" + o.Id?.ToString("D")))),
        CsvText.Field(string.Join("; ", e.Objects.Where(o => o.Label is not null).Select(o => o.Deleted ? o.Label + " (deleted)" : o.Label))),
        CsvText.Field(e.Reason),
        CsvText.Field(e.CorrelationId?.ToString("D")),
        CsvText.Field(e.Details?.GetRawText()));
}
