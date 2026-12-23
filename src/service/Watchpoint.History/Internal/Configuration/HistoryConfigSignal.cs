namespace Watchpoint.History.Internal.Configuration;

/// <summary>Tells the running history service that its configuration was published: it does not wait for the next refresh.</summary>
internal sealed class HistoryConfigSignal : IDisposable
{
    private readonly SemaphoreSlim _retention = new(0, 1);
    private int _policies;

    /// <summary>The policy overrides changed.</summary>
    public void PoliciesChanged() => Interlocked.Exchange(ref _policies, 1);

    /// <summary>Whether the policy overrides changed since the last call.</summary>
    /// <returns><see langword="true"/> once per change.</returns>
    public bool TakePolicies() => Interlocked.Exchange(ref _policies, 0) == 1;

    /// <summary>The retention changed.</summary>
    public void RetentionChanged()
    {
        try
        {
            _retention.Release();
        }
        catch (SemaphoreFullException)
        {
            // A change is waiting to be applied already: the pass reads the newest settings.
        }
    }

    /// <summary>Waits for a change of the retention.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task that completes with the change.</returns>
    public Task WaitRetentionAsync(CancellationToken ct) => _retention.WaitAsync(ct);

    /// <inheritdoc />
    public void Dispose() => _retention.Dispose();
}

/// <summary>Opens when the node's schema migrations have run: the history service creates its tables after them, not at the same time.</summary>
internal sealed class HistorySchemaGate
{
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Lets the history service start.</summary>
    public void Open() => _opened.TrySetResult();

    /// <summary>Waits until the gate is open.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public Task WaitAsync(CancellationToken ct) => _opened.Task.WaitAsync(ct);
}
