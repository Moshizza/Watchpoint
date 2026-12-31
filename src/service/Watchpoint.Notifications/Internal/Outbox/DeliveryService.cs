using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// Runs one delivery loop per enabled channel instance (spec NOT §7): each loop claims and delivers batches, waits for new messages (or the
/// poll interval) when idle, and backs off after errors. Loops start for instances added later.
/// </summary>
internal sealed class DeliveryService(
    DeliveryWorker worker,
    ChannelRegistry channels,
    NotificationConfigStore config,
    OutboxSignal signal,
    OutboxStore outbox,
    NotificationsMetrics metrics,
    IOptions<NotificationsOptions> options,
    TimeProvider time,
    ILogger<DeliveryService> logger,
    NotificationsReady ready) : BackgroundService, IOutsideWork
{
    private readonly Dictionary<string, Task> _loops = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _changed = new(0, 1);

    public string Name => "Deliveries";

    public void BeginNothing()
    {
        // FinishAsync stops at once: the messages that wait are in the database.
    }

    public Task FinishAsync(CancellationToken ct) => StopAsync(ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ready.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        config.Changed += OnChanged;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    foreach (var instance in await channels.InstancesAsync(stoppingToken).ConfigureAwait(false))
                    {
                        if (!_loops.ContainsKey(instance))
                        {
                            _loops[instance] = LoopAsync(instance, stoppingToken);
                        }
                    }

                    foreach (var (channel, depth) in await outbox.DepthAsync(stoppingToken).ConfigureAwait(false))
                    {
                        metrics.QueueDepth(channel, depth);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    NotificationsLog.WorkerFailed(logger, ex, "*");
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await _changed.WaitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // periodic refresh
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
        finally
        {
            config.Changed -= OnChanged;
            await Task.WhenAll(_loops.Values).ConfigureAwait(false);
        }
    }

    private void OnChanged()
    {
        if (_changed.CurrentCount == 0)
        {
            _changed.Release();
        }
    }

    private async Task LoopAsync(string instance, CancellationToken ct)
    {
        await Task.Yield();
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await worker.RunOnceAsync(instance, ct).ConfigureAwait(false) == 0)
                {
                    await signal.WaitAsync(instance, options.Value.PollInterval, time, ct).ConfigureAwait(false);
                }

                backoff = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                NotificationsLog.WorkerFailed(logger, ex, instance);
                try
                {
                    await Task.Delay(backoff, time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, TimeSpan.FromMinutes(1).Ticks));
            }
        }
    }
}
