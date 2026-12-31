namespace Watchpoint.Kernel.Shutdown;

/// <summary>
/// A token that is cancelled some time after another one: what already happened outside is still noted when the node stops or a request
/// ends (spec K §6.3). It ends with <see cref="Dispose"/>.
/// </summary>
public sealed class OutlastingToken : IDisposable
{
    private readonly CancellationTokenSource _source = new();
    private readonly ITimer _timer;
    private readonly CancellationTokenRegistration _stop;

    /// <summary>Begins to follow a token.</summary>
    /// <param name="by">How long after <paramref name="stop"/> this one is cancelled.</param>
    /// <param name="time">The clock.</param>
    /// <param name="stop">The token it outlasts; when it is cancelled already, the time begins now.</param>
    public OutlastingToken(TimeSpan by, TimeProvider time, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(time);
        Token = _source.Token;
        _timer = time.CreateTimer(_ => Cancel(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _stop = stop.UnsafeRegister(_ => _timer.Change(by, Timeout.InfiniteTimeSpan), null);
    }

    /// <summary>Gets the token.</summary>
    public CancellationToken Token { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Dispose();
        _timer.Dispose();
        _source.Dispose();
    }

    private void Cancel()
    {
        try
        {
            _source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It ended just now.
        }
    }
}
