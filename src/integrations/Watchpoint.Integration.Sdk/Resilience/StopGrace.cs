namespace Watchpoint.Integration.Sdk.Resilience;

/// <summary>
/// The time to finish what was begun when a connector stops (INT S4): once an event is reported, its flush, its cursor and its
/// acknowledgement go on past the stop, for a moment. Cut off there, the event is kept and its source does not know it, so the next
/// instance reports it again.
/// </summary>
public sealed class StopGrace : IDisposable
{
    /// <summary>How long it may go on after the stop: well within the time a connector has to stop.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _late = new();
    private readonly CancellationTokenRegistration _stopped;

    /// <summary>Begins; the time counts from the stop.</summary>
    /// <param name="stopping">Cancelled when the connector stops.</param>
    public StopGrace(CancellationToken stopping) => _stopped = stopping.Register(() => _late.CancelAfter(Duration));

    /// <summary>Gets the token for what is to be finished: cancelled <see cref="Duration"/> after the stop.</summary>
    public CancellationToken Token => _late.Token;

    /// <inheritdoc />
    public void Dispose()
    {
        _stopped.Dispose();
        _late.Dispose();
    }
}
