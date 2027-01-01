namespace Watchpoint.Licensing.Contracts;

/// <summary>Publishes what happens to the clock of a server (spec LIC §7.6); the host connects it to the system events.</summary>
public interface ILicenceClockEvents
{
    /// <summary>Publishes a change; it throws when that fails, and is asked again later.</summary>
    /// <param name="change">The change.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when it is published.</returns>
    Task PublishAsync(SystemClockChange change, CancellationToken ct);
}

/// <summary>A change of the system clock of a server that is no usual correction.</summary>
/// <param name="Before">What the clock would have said without it.</param>
/// <param name="After">What it says.</param>
/// <param name="AtStart">Whether it was found when the server started: it may just have been switched off.</param>
/// <param name="More">How many further changes this stands for: they are told together, once an hour at most.</param>
public sealed record SystemClockChange(DateTimeOffset Before, DateTimeOffset After, bool AtStart, int More = 0)
{
    /// <summary>Gets by how much the clock went forward, or back when it is negative.</summary>
    public TimeSpan By => After - Before;
}
