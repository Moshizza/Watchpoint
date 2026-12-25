using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Internal.History;

/// <summary>
/// Copies what the runs did from <c>WP_AUT</c> into the database, for lists (spec AUT §7.6), on the node that runs the automations. The engine does not wait for it:
/// without the database the automations go on, and the rows follow when it is back.
/// </summary>
/// <param name="history">The tables.</param>
/// <param name="runs">The runs.</param>
/// <param name="catalog">The names of the automations.</param>
/// <param name="consumers">Follows the log.</param>
/// <param name="identity">Which log it is.</param>
/// <param name="registry">The record kinds.</param>
/// <param name="options">How long runs are kept.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
internal sealed class RunHistoryWriter(IRunHistoryStore history, RunStore runs, AutomationCatalog catalog, ILogConsumerFactory consumers, IEventLogIdentity identity,
    ILogRecordTypeRegistry registry, AutomationsOptions options, TimeProvider time, ILogger<RunHistoryWriter> logger)
{
    /// <summary>A run that did not end after this time and that no node knows is one whose end was lost.</summary>
    public static readonly TimeSpan LostAfter = RunStore.Memory + TimeSpan.FromMinutes(10);

    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _retry = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _tidy = TimeSpan.FromHours(1);

    private static readonly IReadOnlyList<string> _kinds =
    [
        AutomationRecords.StartRequested, AutomationRecords.CancelRequested, AutomationRecords.RunStarted, AutomationRecords.RunQueued, AutomationRecords.StartSkipped,
        AutomationRecords.StepStarted, AutomationRecords.RunHeld, AutomationRecords.RunResumed, AutomationRecords.CommandSent, AutomationRecords.StepCompleted, AutomationRecords.RunFinished,
    ];

    private long _written;

    /// <summary>Writes until the lease is lost or the node stops.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public Task RunAsync(CancellationToken ct) => Task.WhenAll(RepeatAsync(FollowAsync, _retry, ct), RepeatAsync(TidyAsync, _tidy, ct));

    /// <summary>Ends rows whose end the log lost, and deletes those that are too old.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task TidyAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var open = await history.UnfinishedAsync(now - LostAfter, ct).ConfigureAwait(false);
        if (open.Count > 0 && Volatile.Read(ref _written) >= runs.Position)
        {
            var lost = open.Where(r => !runs.Knows(AutomationRunId.From(r))).ToList();
            await history.EndAsync(lost, AutomationErrors.RunInterrupted, now, ct).ConfigureAwait(false);
        }

        await history.DeleteAsync(now - TimeSpan.FromDays(options.HistoryDays), ct).ConfigureAwait(false);
    }

    private async Task FollowAsync(CancellationToken ct)
    {
        var generation = identity.Generation(LogStream.Aut);
        var at = await history.PositionAsync(ct).ConfigureAwait(false);

        // Another log than the tables were written from is read from its beginning: a record that is in them already changes nothing.
        var from = at.Generation == generation ? at.Position : 0;
        await foreach (var batch in consumers.FollowAsync(LogStream.Aut, _kinds, from + 1, 200, _poll, ct).ConfigureAwait(false))
        {
            if (identity.Generation(LogStream.Aut) != generation)
            {
                return;
            }

            var records = batch.Records.Where(registry.CanRead).ToList();
            if (records.Count > 0)
            {
                var to = (generation, batch.Position);
                if (!await history.ApplyAsync(at, to, [.. records.Select(RunFold.RowOf).Distinct()], NameOf, fold => records.ForEach(r => fold.Apply(r, registry)), ct).ConfigureAwait(false))
                {
                    // Another node wrote them: look where it is.
                    return;
                }

                at = to;
            }

            Volatile.Write(ref _written, batch.Position);
        }
    }

    private string NameOf(AutomationId id) => catalog.All.GetValueOrDefault(id)?.Automation?.Name.Default ?? id.Value.ToString("D");

    private async Task RepeatAsync(Func<CancellationToken, Task> work, TimeSpan pause, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await work(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The loop must go on, else the lists stay behind for good.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                AutomationsLog.HistoryFailed(logger, ex);
            }

            await Task.Delay(pause, time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
