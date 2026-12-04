using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>Appends operator notes to the log (spec EVT §7).</summary>
internal sealed class OperatorNotes(IEventLogWriter writer, ILogRecordTypeRegistry registry, TimeProvider time, EventsMetrics? metrics = null)
{
    public async Task<Result<Guid>> AddAsync(OperatorNoteRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = request.Text?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/text")]);
        }

        if (text.Length > EventJournalLimits.MaxNoteLength)
        {
            return EventErrors.NoteTooLong(EventJournalLimits.MaxNoteLength);
        }

        var body = new OperatorNoteBody(text, request.Location?.Value, request.Attachments);
        var json = registry.SerializeBody(HistoryRecordKinds.OperatorNote, body);
        var origin = new RecordOrigin(RecordOriginType.User, request.Author.Value);
        var id = Guid.CreateVersion7();
        var now = time.GetUtcNow();
        if (request.Device is { } device)
        {
            await writer.AppendAsync(
                [new LogEnvelope(id, HistoryRecordKinds.OperatorNote, now, null, Partitioning.Of(device), device, null, origin, RecordCorrelation.None, json)], ct)
                .ConfigureAwait(false);
        }
        else
        {
            await writer.AppendGlobalAsync(
                LogStream.Sys, new LogEnvelope(id, HistoryRecordKinds.OperatorNote, now, null, 0, null, null, origin, RecordCorrelation.None, json), ct)
                .ConfigureAwait(false);
        }

        metrics?.Recorded("operator", Watchpoint.Model.Contracts.Severity.Normal);
        return id;
    }
}
