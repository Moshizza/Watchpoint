using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>Wakes the delivery worker of a channel instance when messages were queued for it.</summary>
internal sealed class OutboxSignal
{
    private readonly ConcurrentDictionary<string, Channel<bool>> _signals = new(StringComparer.Ordinal);

    /// <summary>Wakes the worker; a wake-up that is still waiting serves for all. Senders may call it at the same time.</summary>
    public void Notify(string instance) => For(instance).Writer.TryWrite(true);

    /// <summary>Waits until messages were queued for the instance or the timeout elapsed.</summary>
    public async Task WaitAsync(string instance, TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            _ = time;
            await For(instance).Reader.ReadAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // timeout
        }
    }

    private Channel<bool> For(string instance) => _signals.GetOrAdd(instance,
        static _ => Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite }));
}
