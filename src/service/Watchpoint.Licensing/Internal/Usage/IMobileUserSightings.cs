using Watchpoint.Kernel.Ids;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>
/// Tracks which users have had a mobile session, to answer the 30-day named-user window (spec LIC §6): active
/// mobile sessions come and go, so the module keeps its own rolling record of "last seen on mobile" per user.
/// </summary>
internal interface IMobileUserSightings
{
    /// <summary>Records that a user was seen on a mobile session at <paramref name="at"/> (upserts the latest time).</summary>
    /// <param name="user">The user id.</param>
    /// <param name="at">When the user was seen.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    Task RecordSeenAsync(UserId user, DateTimeOffset at, CancellationToken ct);

    /// <summary>Counts distinct users last seen at or after <paramref name="since"/>.</summary>
    /// <param name="since">The start of the window (inclusive).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The distinct user count.</returns>
    Task<int> CountSinceAsync(DateTimeOffset since, CancellationToken ct);
}
