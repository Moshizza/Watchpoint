using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Time;
using Watchpoint.Reports.Internal.Runs;

namespace Watchpoint.Reports.Internal.Schedules;

/// <summary>Wakes the worker of this node when a schedule was due.</summary>
internal sealed class ScheduleSignal : IDisposable
{
    private readonly SemaphoreSlim _set = new(0, 1);

    public void Dispose() => _set.Dispose();

    public void Set()
    {
        lock (_set)
        {
            if (_set.CurrentCount == 0)
            {
                _set.Release();
            }
        }
    }

    public Task WaitAsync(CancellationToken ct) => _set.WaitAsync(ct);
}

/// <summary>
/// Makes the reports of the schedules one after the other, on the node that holds the lease <c>reports.schedules</c> (spec RPT §8.2). They
/// wait in the database: a node that stops leaves them to the next one.
/// </summary>
internal sealed partial class ScheduleWorker(ILeaseGate gate, RunStore runs, RunService service, ReportDelivery delivery, ScheduleSignal signal, TimeProvider time, ILogger<ScheduleWorker> logger) : IAsyncDisposable
{
    public const string LeaseName = "reports.schedules";

    /// <summary>How often a report is begun before it is given up: one that stops the node must not do so for ever.</summary>
    public const int MaxAttempts = 3;

    /// <summary>How often the database is asked: another node may have put them there.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan _purge = TimeSpan.FromHours(24);

    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private DateTimeOffset _purged = DateTimeOffset.MinValue;

    /// <summary>Starts; the schema must be ready.</summary>
    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        if (_loop is { } loop)
        {
            await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stop.Dispose();
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var lost = await gate.WaitUntilHeldAsync(LeaseName, ct).ConfigureAwait(false);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lost);

                // Nobody else makes them now: what is being made was left by a node that stopped, or by an error here.
                await runs.RequeueAsync(MaxAttempts, time.GetUtcNow(), either.Token).ConfigureAwait(false);
                await delivery.SendAsync(either.Token).ConfigureAwait(false);
                while (true)
                {
                    while (await runs.NextScheduledAsync(either.Token).ConfigureAwait(false) is { } run)
                    {
                        await service.MakeAsync(run, either.Token).ConfigureAwait(false);
                        await delivery.SendAsync(either.Token).ConfigureAwait(false);
                    }

                    // What could not be sent, or was noted by another node.
                    await delivery.SendAsync(either.Token).ConfigureAwait(false);

                    if (time.GetUtcNow() - _purged > _purge)
                    {
                        await runs.PurgeAsync(time.GetUtcNow(), RunService.Retention, either.Token).ConfigureAwait(false);
                        _purged = time.GetUtcNow();
                    }

                    using var round = CancellationTokenSource.CreateLinkedTokenSource(either.Token);
                    await Task.WhenAny(signal.WaitAsync(round.Token), Task.Delay(Interval, time, round.Token)).ConfigureAwait(false);
                    await round.CancelAsync().ConfigureAwait(false);
                    either.Token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException)
            {
                // The node stops, or the lease is lost: wait for it again.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogFailed(ex);
                await Task.Delay(Interval, time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    [LoggerMessage(EventId = 3273, Level = LogLevel.Error, Message = "The reports of the schedules could not be made; trying again")]
    private partial void LogFailed(Exception exception);
}
