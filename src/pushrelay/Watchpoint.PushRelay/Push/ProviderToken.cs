namespace Watchpoint.PushRelay.Push;

/// <summary>The provider gives the relay no token: its account or key is not right, or not any more.</summary>
internal sealed class NoProviderTokenException : Exception;

/// <summary>A token that is made or fetched once and used until shortly before its end, also by many requests at the same time.</summary>
internal sealed class ProviderToken(TimeProvider time, Func<CancellationToken, Task<(string Value, TimeSpan Use)>> make) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Value, DateTimeOffset Until)? _current;

    /// <param name="refused">A token that the provider did not take: another one is made, once for all who have it.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<string> GetAsync(string? refused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_current is not { } current || current.Until <= time.GetUtcNow() || current.Value == refused)
            {
                var (value, use) = await make(ct);
                _current = current = (value, time.GetUtcNow() + use);
            }

            return current.Value;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
