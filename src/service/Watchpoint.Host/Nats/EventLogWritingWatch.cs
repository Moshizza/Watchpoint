using Watchpoint.Api.Contracts.Live;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Host.Nats;

/// <summary>
/// Says that the event log records nothing (spec HST §7.5, #868): at once on every screen of this node, from memory because an event would go through the
/// same log; and afterwards in the journal, as one record with how many reports were not recorded and from when to when. The screens show the drained
/// node too (CLU §10): they have one line for both, and the log goes first.
/// </summary>
/// <param name="node">The settings of the node.</param>
/// <param name="writes">What the log takes.</param>
/// <param name="events">The journal.</param>
/// <param name="screens">The screens.</param>
/// <param name="time">The time.</param>
/// <param name="logger">The logger.</param>
/// <param name="guard">The guard of the node's own server; <see langword="null"/>: the server is not the node's own.</param>
/// <param name="placement">The place of work, in a cluster.</param>
/// <param name="membership">The members, in a cluster.</param>
internal sealed partial class EventLogWritingWatch(
    NodeSettings node, IEventLogWriteStatus writes, ISystemEventPublisher events, ILiveSystemPublisher screens, TimeProvider time, ILogger<EventLogWritingWatch> logger,
    EventLogDiskGuard? guard = null, IPlacementStatus? placement = null, IClusterMembership? membership = null) : BackgroundService
{
    internal const string EventKind = "eventLog.notRecorded";
    internal const string LogFull = "eventLogFull";
    internal const string LogNotWriting = "eventLogNotWriting";

    /// <summary>The code of the alert for a drained node that nobody replaces.</summary>
    internal const string DrainedAlone = "drainedAlone";

    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private string? _shown;

    /// <summary>Gets how this node gets its records into the log, for its health. Whenever the screens have the line about the log, it says why.</summary>
    public EventLogWritingSample Sample
    {
        get
        {
            var lost = writes.Unrecorded;
            var refused = writes.Refused;
            var (stop, since, words) = guard switch
            {
                { Problem: { } problem } => (problem.Full ? EventLogStop.DiskFull : EventLogStop.CannotWrite, problem.Since, problem.Words),
                { } when refused.Count > 0 && IsFull(refused) => (EventLogStop.DiskFull, refused.Min(r => r.Since), null),
                _ when refused.Count > 0 => (guard is null ? EventLogStop.ForeignServer : EventLogStop.NotTaken, refused.Min(r => r.Since), string.Join(", ", refused.Select(r => r.Stream))),
                _ => (EventLogStop.None, (DateTimeOffset?)null, (string?)null),
            };
            return new EventLogWritingSample(stop, since, Alone || refused.Count > 0, stop == EventLogStop.DiskFull ? guard!.FreeBytes : null, words, guard?.MarginMissing == true,
                lost?.Count ?? 0, lost?.From, lost?.To);
        }
    }

    private bool Alone => membership is null || membership.Members.Count <= 1;

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (placement is not null)
        {
            placement.Changed += Show;
        }

        Show();
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (placement is not null)
        {
            placement.Changed -= Show;
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (writes.Unrecorded is { } lost)
        {
            LogNotTold(logger, lost.Count, lost.From, lost.To);
        }
    }

    /// <summary>Shows what there is to say now.</summary>
    internal void Show()
    {
        lock (_gate)
        {
            var alert = Alert();
            if (!string.Equals(alert, _shown, StringComparison.Ordinal))
            {
                _shown = alert;
                screens.SetClusterAlert(alert);
            }
        }
    }

    /// <summary>Tells the journal what it did not get, once the log takes records again.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    internal async Task TellAsync(CancellationToken ct)
    {
        if (writes.ToTell() is not { } lost)
        {
            return;
        }

        try
        {
            await events.PublishAsync(lost.Id, EventKind, new Dictionary<string, WpValue>(StringComparer.Ordinal)
            {
                ["node"] = WpValue.String(node.Node.Name),
                ["count"] = WpValue.Int(lost.Count),
                ["from"] = WpValue.String(lost.From.ToString("O")),
                ["to"] = WpValue.String(lost.To.ToString("O")),
            }, null, RecordOrigin.System, ct).ConfigureAwait(false);
        }
        catch (PipelineException)
        {
            // Not yet: the same record at the next turn.
            return;
        }

        writes.Told(lost.Id);
        LogTold(logger, lost.Count, lost.From, lost.To);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var telling = Task.CompletedTask;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_interval, time, stoppingToken).ConfigureAwait(false);
                Show();

                // Beside it: a log that goes away again keeps the record waiting, and the line must not wait for that.
                if (telling.IsCompleted)
                {
                    var told = telling;
                    telling = TellAsync(stoppingToken);
                    await told.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Looked at again; it must not end the host.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex);
            }
        }
    }

    /// <summary>Whether streams refuse because the disk of this node is full, although the guard has no problem at the moment.</summary>
    private bool IsFull(IReadOnlyList<StreamRefusal> refused) => guard?.IsFullSince(refused.Min(r => r.Since)) == true;

    private string? Alert()
    {
        // One full disk of several does not stop the log: the others take the records. A stream counts as silent after 15 s only (PIP §7.3), so neither a
        // restart of the server nor a new leader is an alert.
        var problem = guard?.Problem;
        var refused = writes.Refused;
        if ((problem is not null && Alone) || refused.Count > 0)
        {
            return problem?.Full ?? IsFull(refused) ? LogFull : LogNotWriting;
        }

        return placement?.IsDrainedAlone == true ? DrainedAlone : null;
    }

    [LoggerMessage(EventId = 1183, Level = LogLevel.Warning, Message = "{Count} reports of devices could not be recorded between {From} and {To}; the journal has an entry about it")]
    private static partial void LogTold(ILogger logger, long count, DateTimeOffset from, DateTimeOffset to);

    [LoggerMessage(EventId = 1184, Level = LogLevel.Warning, Message = "{Count} reports of devices could not be recorded between {From} and {To}, and the event log did not take the entry about it")]
    private static partial void LogNotTold(ILogger logger, long count, DateTimeOffset from, DateTimeOffset to);

    [LoggerMessage(EventId = 1185, Level = LogLevel.Warning, Message = "It could not be said whether the event log writes")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
