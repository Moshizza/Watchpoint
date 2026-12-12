namespace Watchpoint.Alarms.Internal.Configuration;

/// <summary>A held write gate, released once on dispose: the configuration applier keeps it from its prepare to its complete or abort (CFG §7.1).</summary>
/// <param name="gate">The gate, already entered.</param>
internal sealed class GateLease(SemaphoreSlim gate) : IDisposable
{
    private int _released;

    /// <summary>Enters a gate.</summary>
    /// <param name="gate">The gate.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The lease.</returns>
    public static async Task<IDisposable> EnterAsync(SemaphoreSlim gate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gate);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new GateLease(gate);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            gate.Release();
        }
    }
}
