using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Retention;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Privacy;

/// <summary>
/// Removes the personal data of rows older than the personal data retention (spec HIS §12): day by day, one node at a time, resting
/// between two days. A failed pass is retried with back-off and goes on where it stopped.
/// </summary>
internal sealed class PrivacyPurger(
    IHistoryStore store,
    PersonalFields fields,
    PseudonymKeys keys,
    HistorySettings settings,
    TimeProvider time,
    IAuditSink audit,
    HistoryPassLog passes,
    ILogger<PrivacyPurger> logger,
    PersonalDataLimit? current = null)
{
    /// <summary>Purges every <see cref="HistorySettings.PrivacyInterval"/> until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var retry = settings.RetryDelayMin;
        try
        {
            while (true)
            {
                if (await TickAsync(ct).ConfigureAwait(false))
                {
                    retry = settings.RetryDelayMin;
                    await Task.Delay(settings.PrivacyInterval, time, ct).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(retry, time, ct).ConfigureAwait(false);
                    retry = retry + retry < settings.RetryDelayMax ? retry + retry : settings.RetryDelayMax;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>Runs one pass.</summary>
    /// <returns><see langword="false"/> when it failed and must be retried.</returns>
    public async Task<bool> TickAsync(CancellationToken ct)
    {
        var purged = new Purged(new Dictionary<string, long>(StringComparer.Ordinal));
        try
        {
            await PurgeAsync(purged, ct).ConfigureAwait(false);
            passes.Succeeded(HistoryJobKind.Privacy);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The database or the vault may be unavailable: the pass is retried with back-off.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            HistoryLog.PrivacyFailed(logger, ex.GetType().Name);
            passes.Failed(HistoryJobKind.Privacy, ex);
            return false;
        }
        finally
        {
            // Also after a failure or a stop: what was purged is purged.
            await RecordAsync(purged).ConfigureAwait(false);
        }
    }

    /// <summary>A dry run of the purge.</summary>
    public async Task<HistoryPurgePreview> PreviewPurgeAsync(CancellationToken ct)
    {
        var before = Midnight(await BeforeAsync(ct).ConfigureAwait(false));
        return new HistoryPurgePreview(before, await store.Privacy.CountPersonalRowsAsync(before, fields.All(), ct).ConfigureAwait(false));
    }

    private static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static DateOnly Month(DateOnly day) => new(day.Year, day.Month, 1);

    /// <summary>The first day that keeps its personal data: a day is purged once all of it is past the limit.</summary>
    private async Task<DateOnly> BeforeAsync(CancellationToken ct) => DateOnly.FromDateTime((time.GetUtcNow() - await LimitAsync(ct).ConfigureAwait(false)).UtcDateTime);

    private async Task<TimeSpan> LimitAsync(CancellationToken ct) =>
        HistoryRetentionSettings.Resolve(await store.GetRetentionOverridesAsync(ct).ConfigureAwait(false), logger).PersonalFields;

    /// <summary>With an archive, rows that leave before the personal data limit are purged when they leave.</summary>
    private async Task<IReadOnlyDictionary<string, DateOnly>> ArchiveDueAsync(CancellationToken ct)
    {
        if (settings.ArchivePath is null)
        {
            return new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        }

        var retention = HistoryRetentionSettings.Resolve(await store.GetRetentionOverridesAsync(ct).ConfigureAwait(false), logger).ToTableRetention();
        return retention.ToDictionary(r => r.Key, r => DateOnly.FromDateTime((time.GetUtcNow() - r.Value).UtcDateTime), StringComparer.Ordinal);
    }

    private async Task PurgeAsync(Purged purged, CancellationToken ct)
    {
        // On every node, also where another one purges: the live state of its partitions has the same limit (spec STA §6.7).
        var limit = await LimitAsync(ct).ConfigureAwait(false);
        current?.Set(limit);
        var session = await store.Privacy.TryBeginPurgeAsync(ct).ConfigureAwait(false);
        if (session is null)
        {
            // Another node purges, and reports it.
            return;
        }

        await using (session.ConfigureAwait(false))
        {
            await session.AddPersonalFieldsAsync(fields.All(), ct).ConfigureAwait(false);
            purged.Before = DateOnly.FromDateTime((time.GetUtcNow() - limit).UtcDateTime);
            var sooner = await ArchiveDueAsync(ct).ConfigureAwait(false);
            var plan = await session.PlanAsync(purged.Before, sooner, ct).ConfigureAwait(false);
            var firstPurge = plan.FirstPurge ?? time.GetUtcNow();
            for (var i = 0; i < plan.Days.Count; i++)
            {
                var day = plan.Days[i];
                passes.Behind(HistoryJobKind.Privacy, Late(plan.Days.Skip(i), limit, firstPurge));
                var started = time.GetTimestamp();
                var rows = await session.PurgeDayAsync(day, (references, token) => keys.ReplaceAsync(Month(day.Day), references, token), ct).ConfigureAwait(false);
                purged.Add(day, rows);
                if (rows > 0)
                {
                    var took = time.GetElapsedTime(started);
                    await Task.Delay(took < settings.PrivacyRestMax ? took : settings.PrivacyRestMax, time, ct).ConfigureAwait(false);
                }
            }

            // Asked again: rows can have come for a day of a month that is otherwise done.
            var left = await session.PlanAsync(purged.Before, sooner, ct).ConfigureAwait(false);
            await keys.DestroyAsync(purged.Before, left.Days.Select(d => Month(d.Day)).ToHashSet(), ct).ConfigureAwait(false);
            await session.ForgetDroppedDaysAsync(ct).ConfigureAwait(false);
            passes.Behind(HistoryJobKind.Privacy, TimeSpan.Zero);
        }
    }

    /// <summary>How long the oldest day has been due. The rows of before the first purge count from that purge on.</summary>
    private TimeSpan Late(IEnumerable<HistoryPurgeDay> days, TimeSpan limit, DateTimeOffset firstPurge)
    {
        var due = Midnight(days.Min(d => d.Day).AddDays(1)) + limit;
        return time.GetUtcNow() - (due > firstPurge ? due : firstPurge);
    }

    private async Task RecordAsync(Purged purged)
    {
        if (purged.Rows.Values.Sum() is not (> 0 and var rows))
        {
            return;
        }

        HistoryLog.PrivacyPurged(logger, rows, purged.Days);
        var details = JsonSerializer.SerializeToElement(new
        {
            before = purged.Before.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            days = purged.Days,
            rows = purged.Rows,
        });
        try
        {
            await audit.WriteAsync(
                new AuditRecord(new AuditAction("privacy.personalDataPurged"), AuditOutcome.Success, AuditActor.System("history"), [], null, details, AuditSeverity.Sensitive),
                CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The rows are purged already; the log entry above stays as the trace.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            HistoryLog.PrivacyFailed(logger, "audit: " + ex.GetType().Name);
        }
    }

    private sealed class Purged(Dictionary<string, long> rows)
    {
        public Dictionary<string, long> Rows { get; } = rows;

        public DateOnly Before { get; set; }

        public int Days { get; private set; }

        public void Add(HistoryPurgeDay day, long changed)
        {
            if (changed > 0)
            {
                Days++;
                Rows[day.Table] = Rows.GetValueOrDefault(day.Table) + changed;
            }
        }
    }
}
