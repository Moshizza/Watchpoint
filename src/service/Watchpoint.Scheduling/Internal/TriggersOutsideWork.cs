using Watchpoint.Kernel.Shutdown;

namespace Watchpoint.Scheduling.Internal;

/// <summary>The stop of the node (spec SCH §5, HST §5.3): no trigger fires any more, and the callbacks that run end and are noted as handled.</summary>
internal sealed class TriggersOutsideWork(TimeTriggerService triggers, TimeProvider time) : IOutsideWork
{
    /// <summary>So long a callback may go on; then its token is cancelled, and the next node or the next start fires it again.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    public string Name => "TimeTriggers";

    /// <inheritdoc />
    public void BeginNothing() => triggers.Close();

    /// <inheritdoc />
    public async Task FinishAsync(CancellationToken ct)
    {
        using var patience = new CancellationTokenSource(Patience, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, patience.Token);
        if (!await triggers.IdleAsync(either.Token).ConfigureAwait(false))
        {
            triggers.Cut();
            if (!await triggers.IdleAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
            }
        }
    }
}
