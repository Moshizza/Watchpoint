using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Scheduling.Internal;

/// <summary>
/// Lets one node of a cluster fire the time triggers (spec SCH §5, CLU §5): the one that holds the lease, <c>scheduler</c> for those of the site. When a node takes
/// it, and every minute while it holds it, the owners register their triggers again: another node may have taken the request that
/// created one. Then the service catches up what was missed since the stored state.
/// </summary>
internal sealed class SchedulerRunner(
    TimeTriggerService triggers,
    ILeaseGate gate,
    Func<IEnumerable<ITriggerOwner>> owners,
    TimeProvider time,
    ILogger<SchedulerRunner> logger,
    string lease = SchedulerRunner.LeaseName) : IAsyncDisposable
{
    /// <summary>The lease of the triggers of the site.</summary>
    public const string LeaseName = "scheduler";

    /// <summary>How often the owners are asked for their triggers.</summary>
    public static readonly TimeSpan OwnerInterval = TimeSpan.FromMinutes(1);

    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    /// <summary>Starts waiting for the lease; the schema and the owners must be ready.</summary>
    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);

    /// <inheritdoc />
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

    /// <summary>Fires the triggers whenever this node holds the lease, until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that ends at the cancellation.</returns>
    internal async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var lost = await gate.WaitUntilHeldAsync(lease, ct).ConfigureAwait(false);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lost);
                await RegisterAsync(either.Token).ConfigureAwait(false);
                either.Token.ThrowIfCancellationRequested();
                SchedulingLog.SchedulerActive(logger);
                await triggers.ActivateAsync(either.Token).ConfigureAwait(false);
                while (true)
                {
                    await Task.Delay(OwnerInterval, time, either.Token).ConfigureAwait(false);
                    await RegisterAsync(either.Token).ConfigureAwait(false);
                    await triggers.RefreshAsync().ConfigureAwait(false);

                    // The timer counts the time that passes: only a look tells that the clock was set.
                    triggers.ProcessDue(time.GetUtcNow());
                }
            }
            catch (OperationCanceledException)
            {
                // The node stops, or the lease is lost: wait for it again.
            }
#pragma warning disable CA1031 // The lease manager failed: the loop must go on, else nothing ever fires again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                SchedulingLog.TriggerOwnerFailed(logger, ex, lease);
                await Task.Delay(OwnerInterval, time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                triggers.Deactivate();
            }
        }
    }

    private async Task RegisterAsync(CancellationToken ct)
    {
        foreach (var owner in owners())
        {
            try
            {
                await owner.RegisterTriggersAsync(ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One owner must not keep the triggers of the others from firing.
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                SchedulingLog.TriggerOwnerFailed(logger, ex, owner.Owner);
            }
        }
    }
}
