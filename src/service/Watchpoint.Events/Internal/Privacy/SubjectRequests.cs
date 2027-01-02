using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal.Export;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Events.Internal.Privacy;

/// <summary>
/// The requests about one person (spec HIS §12), as jobs: each reads all history. Every one is audited, also when it finds nothing or fails, and nothing is
/// handed out before its audit record is written.
/// </summary>
internal sealed class SubjectRequests(
    IHistoryPrivacy history, IJobRegistry jobs, ExportFiles files, IEventLogStatistics log, IAuditSink audit, IUserNames users, TimeProvider time, IStatePrivacy state,
    ILogger<SubjectRequests> logger, INodeVersions? versions = null, ISubjectErasureRelay? relay = null)
{
    public const string SearchKind = "privacy.search";
    public const string ExportKind = "privacy.export";
    public const string EraseKind = "privacy.erase";
    public const string PreviewKind = "privacy.purgePreview";

    /// <summary>The longest <c>Log:Retention</c> (spec PIP §10), when the event log does not answer.</summary>
    private static readonly TimeSpan _longestLog = TimeSpan.FromDays(30);

    /// <summary>How long the default schedule keeps a backup (spec DEP §9: daily, 14 of them).</summary>
    private static readonly TimeSpan _backups = TimeSpan.FromDays(14);

    private static readonly (string Table, string Name)[] _sections =
        [("events", "events"), ("alarm_timeline", "alarmTitles"), ("property_changes", "propertyChanges")];

    /// <summary>Counts what the next purge removes. It names nobody, so it is not audited.</summary>
    public JobInfo StartPreview(UserId user) =>
        jobs.Start(PreviewKind, user, async (_, ct) => Json(await history.PreviewPurgeAsync(ct).ConfigureAwait(false)));

    public JobInfo StartSearch(UserId user, string person) =>
        jobs.Start(SearchKind, user, (_, ct) => AuditedAsync("privacy.subjectSearched", user, person, null, async trace =>
        {
            var found = await history.FindSubjectAsync(person, ct).ConfigureAwait(false);
            trace.Rows = found.Rows;
            return Json(new
            {
                personRef = person,
                found.Rows,
                found.AlarmTitlesByName,
                found.First,
                found.Last,
                found.RelatedReferences,
                found.Sample,
                eventLogUntil = time.GetUtcNow() + await EventLogWindowAsync(ct).ConfigureAwait(false),
            });
        }));

    public JobInfo StartExport(UserId user, string person) =>
        jobs.Start(ExportKind, user, async (_, ct) =>
        {
            var file = files.Create("json");
            try
            {
                await using (file.ConfigureAwait(false))
                {
                    return await AuditedAsync("privacy.subjectExported", user, person, null, async trace =>
                    {
                        var until = time.GetUtcNow() + await EventLogWindowAsync(ct).ConfigureAwait(false);
                        trace.Rows = await WriteAsync(file, person, until, ct).ConfigureAwait(false);
                        return Json(new
                        {
                            file = Path.GetFileName(file.Name),
                            name = "person-" + time.GetUtcNow().ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".json",
                            rows = trace.Rows,
                            expiresAt = time.GetUtcNow() + ExportFiles.Retention,
                            eventLogUntil = until,
                        });
                    }).ConfigureAwait(false);
                }
            }
            catch
            {
                File.Delete(file.Name);
                throw;
            }
        });

    /// <summary>Why an erase cannot be done now: a node of an older version would keep the person in its live state (spec STA §6.7).</summary>
    public Error? WhyNoErase() => versions?.Mixed is { Count: > 0 } nodes ? EventErrors.EraseMixedVersions(nodes) : null;

    /// <summary>Starts an erase. The request itself is on record first: a node that stops in the middle leaves at least that.</summary>
    public async Task<JobInfo> StartEraseAsync(UserId user, string person, string reason, CancellationToken ct)
    {
        await RecordAsync("privacy.subjectEraseRequested", AuditOutcome.Success, user, person, reason, null, ct).ConfigureAwait(false);
        return jobs.Start(EraseKind, user, (progress, stop) => AuditedAsync("privacy.subjectErased", user, person, reason, async trace =>
        {
            var window = await EventLogWindowAsync(stop).ConfigureAwait(false);

            // Before anything else: an erase that breaks off is asked again, and one that is done was told to all.
            var others = relay is null ? 0 : await relay.KeepAsync(person, stop).ConfigureAwait(false);

            // Then what everybody sees now: from here on an old report does not bring the person back.
            var live = await state.EraseSubjectAsync(person, stop).ConfigureAwait(false);
            var erased = await history.EraseSubjectAsync(
                person,
                (done, percent) =>
                {
                    trace.Rows = done.Rows;
                    progress.Report(percent);
                },
                stop).ConfigureAwait(false);
            trace.Rows = erased.Rows;
            if (relay is not null)
            {
                // That took its time, and the rows of meanwhile are erased here as well: the other sites are told once more, up to now.
                others = await relay.KeepAsync(person, stop).ConfigureAwait(false);
            }

            var now = time.GetUtcNow();
            return Json(new { personRef = person, erased.Days, erased.Rows, liveValues = live, otherSites = others, eventLogUntil = now + window, backupsUntil = now + _backups });
        }));
    }

    public ExportFile? Open(Guid job, UserId user) => files.Open(jobs.Find(job), ExportKind, user);

    private static Result<JsonElement?> Json(object value) => (JsonElement?)JsonSerializer.SerializeToElement(value, ApiJson.Options);

    private async Task<Result<JsonElement?>> AuditedAsync(string action, UserId user, string person, string? reason, Func<Trace, Task<Result<JsonElement?>>> work)
    {
        var trace = new Trace();
        Result<JsonElement?> result;
        try
        {
            result = await work(trace).ConfigureAwait(false);
        }
        catch
        {
            await RecordAsync(action, AuditOutcome.Failure, user, person, reason, trace.Rows, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        await RecordAsync(action, AuditOutcome.Success, user, person, reason, trace.Rows, CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    private async Task RecordAsync(
        string action, AuditOutcome outcome, UserId user, string person, string? reason, IReadOnlyDictionary<string, long>? rows, CancellationToken ct)
    {
        // The reference is an id of the access system; names never come here (spec AUD §13).
        await audit.WriteAsync(
            new AuditRecord(
                new AuditAction(action), outcome, AuditActor.User(user.Value, users.NameOf(user) ?? user.ToString()), [], reason, JsonSerializer.SerializeToElement(new { personRef = person, rows }),
                AuditSeverity.Sensitive),
            ct).ConfigureAwait(false);
        long total = 0;
        foreach (var count in rows?.Values ?? [])
        {
            total += count;
        }

        EventsLog.SubjectRequestFinished(logger, action, outcome, total);
    }

    /// <summary>How long the event log can still hold what the history holds now (spec HIS §12, "Event log window").</summary>
    private async Task<TimeSpan> EventLogWindowAsync(CancellationToken ct) => (await log.ReadAsync(ct).ConfigureAwait(false))?.Retention ?? _longestLog;

    private async Task<IReadOnlyDictionary<string, long>> WriteAsync(Stream output, string person, DateTimeOffset eventLogUntil, CancellationToken ct)
    {
        const int FlushBytes = 64 * 1024;
        var rows = _sections.ToDictionary(s => s.Table, _ => 0L, StringComparer.Ordinal);
        var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
        await using (writer.ConfigureAwait(false))
        {
            writer.WriteStartObject();
            writer.WriteString("personRef", person);
            writer.WriteString("exportedAt", time.GetUtcNow());
            writer.WriteString("eventLogUntil", eventLogUntil);
            var open = -1;
            await foreach (var row in history.ReadSubjectAsync(person, ct).ConfigureAwait(false))
            {
                while (open < 0 || !string.Equals(_sections[open].Table, row.Table, StringComparison.Ordinal))
                {
                    Next();
                }

                using var json = JsonDocument.Parse(row.Json);
                json.WriteTo(writer);
                rows[row.Table]++;
                if (writer.BytesPending > FlushBytes)
                {
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                }
            }

            while (open < _sections.Length - 1)
            {
                Next();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            await writer.FlushAsync(ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);

            void Next()
            {
                if (open >= 0)
                {
                    writer.WriteEndArray();
                }

                writer.WriteStartArray(_sections[++open].Name);
            }
        }

        return rows;
    }

    /// <summary>What a request did until now.</summary>
    private sealed class Trace
    {
        public IReadOnlyDictionary<string, long>? Rows { get; set; }
    }
}
