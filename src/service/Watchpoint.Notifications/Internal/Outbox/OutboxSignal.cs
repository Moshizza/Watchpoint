using System.Collections.Concurrent;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>Wakes the delivery worker of a channel instance when messages were queued for it.</summary>
internal sealed class OutboxSignal
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _signals = new(StringComparer.Ordinal);

    public void Notify(string instance)
    {
        var signal = For(instance);
        if (signal.CurrentCount == 0)
        {
            signal.Release();
        }
    }

    /// <summary>Waits until messages were queued for the instance or the timeout elapsed.</summary>
    public async Task WaitAsync(string instance, TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            _ = time;
            await For(instance).WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // timeout
        }
    }

    private SemaphoreSlim For(string instance) => _signals.GetOrAdd(instance, _ => new SemaphoreSlim(0, 1));
}
