namespace Watchpoint.Notifications.Contracts.Rosters;

/// <summary>Who is on duty in a roster at an instant (spec NOT §10, implemented in T5.05).</summary>
public interface IOnCallResolver
{
    /// <summary>Gets the recipients on duty.</summary>
    /// <param name="roster">The roster.</param>
    /// <param name="now">The instant.</param>
    /// <returns>The users and contacts on duty (empty when the roster is unknown).</returns>
    IReadOnlyList<RecipientRef> OnDuty(RosterId roster, DateTimeOffset now);
}
