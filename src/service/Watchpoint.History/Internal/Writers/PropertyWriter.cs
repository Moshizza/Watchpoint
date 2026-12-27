using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.History.Internal.Policies;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Writers;

/// <summary>
/// Applies the history policy to <c>property</c> records and stores the ones it keeps (spec HIS §6); from these and the <c>health</c> records
/// it finds the times in which a number was not known (§5.1). One consumer reads both, so neither is ahead of the other.
/// </summary>
internal sealed class PropertyWriter(
    ILogRecordTypeRegistry registry,
    IHistoryEnrichment enrichment,
    PolicyResolver policies,
    LastStoredCache cache,
    Privacy.PersonalFields personal,
    IHistoryStore store,
    Gaps.GapRecorder gaps,
    ILogger logger,
    string consumer)
{
    /// <summary>Evaluates the batch and writes the rows to keep. The cache is updated only after the write succeeded, so a repeated attempt decides the same.</summary>
    /// <param name="records">The records of the batch.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of rows inserted.</returns>
    public async Task<int> WriteAsync(IReadOnlyList<LogRecord> records, CancellationToken ct)
    {
        await policies.RefreshAsync(ct).ConfigureAwait(false);
        List<(HistoryPropertyRow Row, PropertyHistoryPolicy Policy)> candidates = [];
        List<Gaps.KnownFrom> known = [];
        foreach (var record in records)
        {
            var envelope = record.Envelope;
            var position = new HistoryLogPosition(record.Generation, record.Sequence);
            if (envelope.Kind == RecordKinds.Health && (envelope.Dev?.Value ?? envelope.Srv?.Value) is { } entity)
            {
                if (Body<HealthRecordBody>(record) is { } health)
                {
                    known.Add(new(entity, HistoryGaps.Unreachable, health.Connectivity is Connectivity.Online or Connectivity.Degraded, envelope.Ts, position));
                }

                continue;
            }

            if (envelope.Kind != RecordKinds.Property || envelope.Dev is not { } device)
            {
                continue;
            }

            if (Body<PropertyRecordBody>(record) is not { } body)
            {
                continue;
            }

            var source = enrichment.ForDevice(device);
            var policy = source is null ? PropertyHistoryPolicy.EveryChange : policies.Resolve(device, source.TypeRef, body.Path);
            var columns = ValueColumns.From(WithoutPersonal(body.Path, body.Value));
            if (source is not null && policies.IsNumber(source.TypeRef, body.Path))
            {
                // With mode "none" the value is not known from its first change on: until then the one stored before holds.
                known.Add(new(device.Value, body.Path, body.Quality == Quality.Good && columns.Num is not null && policy.Mode != HistoryMode.None, envelope.Ts, position));
            }

            if (policy.Mode is HistoryMode.None or HistoryMode.Periodic)
            {
                continue;
            }

            candidates.Add((
                new HistoryPropertyRow(envelope.Ts, device.Value, body.Path, columns.Num, columns.Text, columns.Bool, columns.Json, (short)body.Quality, envelope.Src, envelope.Id),
                policy));
        }

        await gaps.ApplyAsync(known, ct).ConfigureAwait(false);

        // The latest stored row of every deadband property seen for the first time since start (or since the cache was emptied).
        var overlay = new Dictionary<(Guid Device, string Path), HistoryPropertyRow>();
        var missing = candidates
            .Where(c => c.Policy.Mode == HistoryMode.Deadband && !cache.TryGet(c.Row.DeviceId, c.Row.Path, out _))
            .Select(c => (c.Row.DeviceId, c.Row.Path))
            .Distinct()
            .ToList();
        if (missing.Count > 0)
        {
            foreach (var row in await store.GetLastPropertyRowsAsync(missing, ct).ConfigureAwait(false))
            {
                overlay[(row.DeviceId, row.Path)] = row;
            }
        }

        List<HistoryPropertyRow> toStore = [];
        foreach (var (row, policy) in candidates)
        {
            var key = (row.DeviceId, row.Path);
            if (policy.Mode == HistoryMode.Deadband)
            {
                HistoryPropertyRow? last = overlay.TryGetValue(key, out var inBatch) ? inBatch : cache.TryGet(row.DeviceId, row.Path, out var cached) ? cached : null;
                if (!policy.ShouldStore(row, last))
                {
                    continue;
                }

                overlay[key] = row;
            }

            toStore.Add(row);
        }

        var written = await store.WritePropertyChangesAsync(toStore, ct).ConfigureAwait(false);
        foreach (var row in overlay.Values)
        {
            cache.Set(row);
        }

        return written;
    }

    private TBody? Body<TBody>(LogRecord record)
        where TBody : class
    {
        try
        {
            return record.BodyAs<TBody>(registry);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            HistoryLog.RecordSkipped(logger, consumer, record.Envelope.Id, record.Envelope.Kind, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// An object without its personal members (spec HIS §12): a property row has no place that only readers with the personal data
    /// permission see. The event that comes with it keeps the name; the state shows the value whole.
    /// </summary>
    private WpValue WithoutPersonal(string path, WpValue value)
    {
        if (!value.TryAsObject(out var members) || personal.OfProperty(path) is not { Count: > 0 } fields
            || !members.EnumerateObject().Any(m => fields.Contains(m.Name, StringComparer.Ordinal)))
        {
            return value;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var member in members.EnumerateObject().Where(m => !fields.Contains(m.Name, StringComparer.Ordinal)))
            {
                member.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return WpValue.Object(document.RootElement.Clone());
    }
}
