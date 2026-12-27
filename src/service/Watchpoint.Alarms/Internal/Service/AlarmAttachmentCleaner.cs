using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Files.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>
/// Lets go of the files that no comment names and of those of alarms that the retention of the history has removed (spec ALM §7.5), once a day on
/// one node; the collector of the files module then deletes them.
/// </summary>
/// <param name="runtime">The alarms.</param>
/// <param name="gate">The lease of the node that does it.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The log.</param>
/// <param name="history">The history; without it nothing is let go.</param>
/// <param name="files">The files.</param>
/// <param name="references">The entities that use them.</param>
internal sealed class AlarmAttachmentCleaner(AlarmRuntime runtime, ILeaseGate gate, TimeProvider time, ILogger<AlarmAttachmentCleaner> logger,
    IHistoryQueries? history, IFileStore? files, IFileReferences? references) : BackgroundService
{
    /// <summary>The lease of the node that cleans.</summary>
    public const string LeaseName = "alarm-attachments";

    /// <summary>How long after a start the first round is.</summary>
    internal static readonly TimeSpan First = TimeSpan.FromMinutes(10);

    /// <summary>The time between two rounds.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>A younger file is left alone: the history may be behind the log, and keeps an alarm for 30 days at least (HIS §8).</summary>
    internal static readonly TimeSpan MinAge = TimeSpan.FromDays(7);

    /// <summary>One round.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many files were let go.</returns>
    public async Task<int> CleanAsync(CancellationToken ct)
    {
        if (history is null || files is null || references is null)
        {
            return 0;
        }

        var until = time.GetUtcNow() - MinAge;
        var gone = 0;
        var asked = new HashSet<AlarmId>();
        var all = new List<Files.Contracts.FileInfo>();
        foreach (var category in new[] { AlarmAttachments.Category, AlarmAttachments.PictureCategory })
        {
            all.AddRange((await files.ListAsync(category, ct).ConfigureAwait(false)).Where(f => f.CreatedAt < until));
        }

        foreach (var file in all)
        {
            if (AlarmAttachments.AlarmOf(await references.GetAsync(file.Id, ct).ConfigureAwait(false)) is not { } alarm || !asked.Add(alarm))
            {
                continue;
            }

            if (!(await KeptAsync(history, alarm, ct).ConfigureAwait(false)).TryGetValue(out var kept, out var error))
            {
                // Without an answer nothing is known: the next round asks again.
                AlarmsLog.AttachmentsNotCleaned(logger, error.Code.Value);
                return gone;
            }

            // All files of the alarm at once, so that the history is asked once for each alarm.
            foreach (var old in (await references.FilesOfAsync(AlarmAttachments.OwnerModule, AlarmAttachments.EntityType, alarm.Value, ct).ConfigureAwait(false))
                .Where(f => f.CreatedAt < until && kept is not null && !kept.Contains(f.Id) && !(kept.Exists && f.Category.Code == AlarmAttachments.PictureCategory)))
            {
                foreach (var reference in (await references.GetAsync(old.Id, ct).ConfigureAwait(false)).Where(r => AlarmAttachments.AlarmOf([r]) == alarm))
                {
                    gone += (await references.RemoveAsync(reference, ct).ConfigureAwait(false)).IsSuccess ? 1 : 0;
                }
            }
        }

        return gone;
    }

    /// <summary>
    /// The files an alarm keeps: those its comments name and the pictures its actions took, and none once the history no longer has it.
    /// <see langword="null"/> while an open alarm is not in the history yet: then nothing is known.
    /// </summary>
    private async Task<Result<Kept?>> KeptAsync(IHistoryQueries history, AlarmId alarm, CancellationToken ct)
    {
        if (!(await history.GetAlarmTimelineAsync(alarm, ct).ConfigureAwait(false)).TryGetValue(out var timeline, out var error))
        {
            return error;
        }

        if (runtime.Find(alarm) is null)
        {
            if (!(await AlarmAttachments.RaisedAtAsync(history, alarm, timeline, ct).ConfigureAwait(false)).TryGetValue(out var raisedAt, out error))
            {
                return error;
            }

            if (raisedAt is null)
            {
                return Result.Success<Kept?>(new Kept(false, new HashSet<FileId>()));
            }
        }

        return Result.Success(timeline.Count == 0 ? null : new Kept(true, AlarmAttachments.Named(timeline)));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var wait = First;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(wait, time, stoppingToken).ConfigureAwait(false);
                wait = Interval;
                var lost = await gate.WaitUntilHeldAsync(LeaseName, stoppingToken).ConfigureAwait(false);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lost);
                await CleanAsync(either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The node stops, or another node has the lease: it cleans.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AlarmsLog.AttachmentCleaningFailed(logger, ex);
            }
        }
    }

    /// <summary>What is known about the files of an alarm.</summary>
    /// <param name="Exists">Whether the alarm is still there.</param>
    /// <param name="Named">The files its comments name.</param>
    private sealed record Kept(bool Exists, IReadOnlySet<FileId> Named)
    {
        public bool Contains(FileId file) => Named.Contains(file);
    }
}
