namespace Watchpoint.Rights.Internal.Storage;

/// <summary>A held write gate, released once on dispose.</summary>
/// <param name="gate">The gate, already entered.</param>
internal sealed class WriteLease(SemaphoreSlim gate) : IDisposable
{
    private int _released;

    /// <summary>Enters a gate.</summary>
    /// <param name="gate">The gate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lease.</returns>
    public static async Task<IDisposable> EnterAsync(SemaphoreSlim gate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gate);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new WriteLease(gate);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            gate.Release();
        }
    }
}
