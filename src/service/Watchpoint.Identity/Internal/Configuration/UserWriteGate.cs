namespace Watchpoint.Identity.Internal.Configuration;

/// <summary>
/// One writer of the users' configured fields at a time on this node: a publish holds the gate from its prepare to its complete or abort, so
/// that no direct change slips between the check of the last administrator and the commit (spec IDN §4.1).
/// </summary>
internal sealed class UserWriteGate : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Waits for the gate.</summary>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>Disposing it lets the next writer in (once).</returns>
    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        return new Lease(_gate);
    }

    public void Dispose() => _gate.Dispose();

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
