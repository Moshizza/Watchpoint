using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Files.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>
/// Lets go of the files of alarms that the retention of the history has removed (spec ALM §7.4), once a day on one node; the collector of the
/// files module then deletes them.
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
    /// <returns>How many alarms' files were let go.</returns>
    public async Task<int> CleanAsync(CancellationToken ct)
    {
        if (history is null || files is null || references is null)
        {
            return 0;
        }

        var until = time.GetUtcNow() - MinAge;
        var gone = 0;
        var known = new HashSet<AlarmId>();
        foreach (var file in (await files.ListAsync(AlarmAttachments.Category, ct).ConfigureAwait(false)).Where(f => f.CreatedAt < until))
        {
            if (AlarmAttachments.AlarmOf(await references.GetAsync(file.Id, ct).ConfigureAwait(false)) is not { } alarm || !known.Add(alarm) || runtime.Find(alarm) is not null)
            {
                continue;
            }

            if (!(await AlarmAttachments.RaisedAtAsync(history, alarm, ct).ConfigureAwait(false)).TryGetValue(out var raisedAt, out var error))
            {
                // Without an answer nothing is known: the next round asks again.
                AlarmsLog.AttachmentsNotCleaned(logger, error.Code.Value);
                return gone;
            }

            if (raisedAt is null && (await references.ReplaceForEntityAsync(AlarmAttachments.OwnerModule, AlarmAttachments.EntityType, alarm.Value, [], null, null, ct).ConfigureAwait(false)).IsSuccess)
            {
                gone++;
            }
        }

        return gone;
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
}
