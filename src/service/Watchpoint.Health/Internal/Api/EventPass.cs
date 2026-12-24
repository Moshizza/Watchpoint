using Microsoft.Extensions.Logging;

namespace Watchpoint.Health.Internal.Api;

/// <summary>
/// Publishes waiting events beside the caller, one pass at a time, so that the health loop never waits for the event log
/// (spec HLT §6): an append can last <c>Log:AppendTimeout</c> while NATS is away.
/// </summary>
/// <param name="drain">Publishes what waits, in order; <see langword="false"/> when the log is unavailable.</param>
/// <param name="logger">The logger.</param>
internal sealed class EventPass(Func<CancellationToken, Task<bool>> drain, ILogger logger) : IDisposable
{
    /// <summary>How long the node's stop waits for the events that are still to be published.</summary>
    public static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _running = Task.CompletedTask;
    private bool _busy;
    private bool _again;

    /// <summary>Starts a pass, or has the running one look again once it has published everything.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_busy)
            {
                _again = true;
                return;
            }

            _busy = true;
            _again = false;
        }

        _running = RunAsync();
    }

    /// <summary>One last pass; after <see cref="StopLimit"/> the append that waits is given up.</summary>
    /// <param name="time">The clock.</param>
    /// <param name="ct">Cancels the wait, when the host's stop must not take longer.</param>
    /// <returns>A task that completes once the pass is over or given up.</returns>
    public async Task StopAsync(TimeProvider time, CancellationToken ct)
    {
        Start();
        try
        {
            await _running.WaitAsync(StopLimit, time, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
    }

    public void Dispose() => _stop.Dispose();

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                var published = await drain(_stop.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!published || !_again)
                    {
                        _busy = false;
                        return;
                    }

                    _again = false;
                }
            }
        }
        catch (Exception e)
        {
            if (e is not OperationCanceledException)
            {
                HealthLog.LoopFailed(logger, e);
            }

            lock (_gate)
            {
                _busy = false;
            }
        }
    }
}
