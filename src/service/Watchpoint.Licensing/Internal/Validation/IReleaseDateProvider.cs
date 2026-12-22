namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>
/// The release date of the running Watchpoint version, checked against a perpetual licence's <c>supportUntil</c>
/// (spec LIC §7.4). No release calendar exists yet (DEP, M11): the default implementation reports today, so a
/// perpetual licence is only ever flagged once <c>supportUntil</c> is itself in the past.
/// </summary>
internal interface IReleaseDateProvider
{
    /// <summary>Gets the running version's release date.</summary>
    /// <returns>The release date.</returns>
    DateOnly GetReleaseDate();
}

/// <summary>Default <see cref="IReleaseDateProvider"/>: today, in the absence of a release calendar.</summary>
/// <param name="time">Time provider.</param>
internal sealed class TodayReleaseDateProvider(TimeProvider time) : IReleaseDateProvider
{
    /// <inheritdoc />
    public DateOnly GetReleaseDate() => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
}
