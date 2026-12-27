namespace Watchpoint.Video.Internal.Streams;

/// <summary>The part of a recording that one viewer sees (spec VID §6).</summary>
/// <param name="start">Where it starts.</param>
/// <param name="speed">How fast.</param>
internal sealed class Playback(DateTimeOffset start, double speed)
{
    /// <summary>How much older than allowed a position may be: the time between the request and the first picture.</summary>
    public static readonly TimeSpan Connecting = TimeSpan.FromMinutes(1);

    private DateTimeOffset? _began;

    public DateTimeOffset Start => start;

    public double Speed => speed;

    public bool HasBegun => _began is not null;

    /// <summary>The viewer is there.</summary>
    /// <param name="now">The time.</param>
    public void Begin(DateTimeOffset now) => _began ??= now;

    /// <summary>Which time of the recording is shown.</summary>
    /// <param name="now">The time.</param>
    /// <returns>The time in the recording.</returns>
    public DateTimeOffset PositionAt(DateTimeOffset now)
    {
        var position = _began is { } began && now > began ? start + ((now - began) * speed) : start;
        return position < now ? position : now;
    }
}
