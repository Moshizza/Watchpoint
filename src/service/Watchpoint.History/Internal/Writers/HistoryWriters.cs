using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Writers;

/// <summary>One durable consumer of history: its name, stream, kinds and how a batch is written.</summary>
/// <param name="Name">The durable name.</param>
/// <param name="Stream">The stream.</param>
/// <param name="Kinds">The kind filter.</param>
/// <param name="Table">The table written, for metrics.</param>
/// <param name="Write">Writes a batch (already limited to readable records) and returns the number of rows written.</param>
internal sealed record HistoryConsumerDefinition(
    string Name,
    LogStream Stream,
    IReadOnlyList<string> Kinds,
    string Table,
    Func<IReadOnlyList<LogRecord>, CancellationToken, Task<int>> Write)
{
    /// <summary>Gets a value indicating whether records of kinds this node has not registered are left out (false: the consumer reads the JSON body itself).</summary>
    public bool RequiresKnownKind { get; init; } = true;

    /// <summary>Gets what has to be forgotten before this node begins to read: another one may have written since it did last.</summary>
    public Action? BeforeReading { get; init; }

    /// <summary>Gets what runs beside the consumer while this node reads it, and hears of its batches.</summary>
    public Gaps.RecordingWatch? Watch { get; init; }
}

/// <summary>Creates the four consumers of history (spec HIS §5).</summary>
internal sealed class HistoryWriters(
    ILogRecordTypeRegistry registry,
    IHistoryEnrichment enrichment,
    Watchpoint.Model.Contracts.ITypeCatalog catalog,
    IHistoryStore store,
    Policies.PolicyResolver policies,
    Policies.LastStoredCache cache,
    ILoggerFactory loggers,
    Watchpoint.Registry.Contracts.IRegistryCatchUp? registryCatchUp = null,
    Gaps.GapRecorder? gapRecorder = null,
    Gaps.RecordingWatch? watch = null)
{
    /// <summary>
    /// A record may be of a device another node created a moment ago (spec PIP §7.6): the registry is compared first, or the row would be written
    /// without its source or not at all. When it cannot be, the consumer tries the records again.
    /// </summary>
    private async Task<int> WriteKnownAsync(HistoryConsumerDefinition definition, IReadOnlyList<LogRecord> records, CancellationToken ct)
    {
        if (records.Any(r => !enrichment.Knows(r.Envelope)))
        {
            await registryCatchUp!.CatchUpAsync(ct).ConfigureAwait(false);
        }

        return await definition.Write(records, ct).ConfigureAwait(false);
    }

    public IReadOnlyList<HistoryConsumerDefinition> Create()
    {
        var personal = new Watchpoint.Model.Contracts.PersonalData(catalog);
        var events = new EventRowMapper(registry, enrichment, personal);
        var alarms = new AlarmFolder(registry, enrichment);
        var commands = new CommandFolder(enrichment);
        var logger = loggers.CreateLogger("Watchpoint.History");

        Task<int> WriteEvents(string consumer, LogStream stream, IReadOnlyList<LogRecord> records, CancellationToken ct)
        {
            List<HistoryEventRow> rows = [];
            foreach (var record in records)
            {
                try
                {
                    if (events.Map(record, stream) is { } row)
                    {
                        rows.Add(row);
                    }
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
                {
                    HistoryLog.RecordSkipped(logger, consumer, record.Envelope.Id, record.Envelope.Kind, ex.GetType().Name);
                }
            }

            return store.WriteEventsAsync(rows, ct);
        }

        void Skipped(string consumer, LogRecord record, string reason) =>
            HistoryLog.RecordSkipped(logger, consumer, record.Envelope.Id, record.Envelope.Kind, reason);

        var gaps = gapRecorder ?? new Gaps.GapRecorder(store, TimeProvider.System);
        var properties = new PropertyWriter(registry, enrichment, policies, cache, personal, store, gaps, logger, "his-properties");
        IReadOnlyList<HistoryConsumerDefinition> definitions =
        [
            new(HistoryConsumers.Events, LogStream.Log, [RecordKinds.Event, HistoryRecordKinds.SysEvent, HistoryRecordKinds.OperatorNote], "events",
                (records, ct) => WriteEvents(HistoryConsumers.Events, LogStream.Log, records, ct)),
            new(HistoryConsumers.SystemEvents, LogStream.Sys, [HistoryRecordKinds.SysEvent, HistoryRecordKinds.OperatorNote], "events",
                (records, ct) => WriteEvents(HistoryConsumers.SystemEvents, LogStream.Sys, records, ct)),
            new("his-alarms", LogStream.Log, [HistoryRecordKinds.AlarmFilter], "alarms",
                (records, ct) =>
                {
                    var (rows, timeline) = alarms.Fold(records, (r, why) => Skipped("his-alarms", r, why));
                    return store.WriteAlarmsAsync(rows, timeline, ct);
                }),
            new("his-alarms-sys", LogStream.Sys, [HistoryRecordKinds.AlarmFilter], "alarms",
                (records, ct) =>
                {
                    var (rows, timeline) = alarms.Fold(records, (r, why) => Skipped("his-alarms-sys", r, why));
                    return store.WriteAlarmsAsync(rows, timeline, ct);
                }),
            new("his-commands", LogStream.Log, [HistoryRecordKinds.CommandFilter], "commands",
                async (records, ct) => await store.WriteCommandsAsync(
                    await commands.FoldAsync(records, store.GetCommandTimesAsync, (r, why) => Skipped("his-commands", r, why), ct).ConfigureAwait(false), ct).ConfigureAwait(false))
            {
                RequiresKnownKind = false,
            },
            new("his-properties", LogStream.Log, [RecordKinds.Property, RecordKinds.Health], "property_changes", properties.WriteAsync)
            {
                BeforeReading = () =>
                {
                    cache.Clear();
                    gaps.Forget();
                },
                Watch = watch,
            },
        ];
        return registryCatchUp is { HasOtherNodes: true } ? [.. definitions.Select(d => d with { Write = (records, ct) => WriteKnownAsync(d, records, ct) })] : definitions;
    }
}
