namespace Watchpoint.Notifications.Contracts.Rosters;

/// <summary>Who is on duty in a roster at an instant (spec NOT §10).</summary>
public interface IOnCallResolver
{
    /// <summary>Gets who is on duty.</summary>
    /// <param name="roster">The roster.</param>
    /// <param name="at">The instant.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Who is on duty and the fallback, or <see langword="null"/> when the roster does not exist.</returns>
    Task<OnCallDuty?> AtAsync(RosterId roster, DateTimeOffset at, CancellationToken ct);
}

/// <summary>Who a roster names at an instant.</summary>
/// <param name="OnDuty">The users and contacts on duty, in the order in which they are called; empty when nobody is.</param>
/// <param name="Fallback">Who is told when nobody is on duty or none of them can be reached.</param>
public sealed record OnCallDuty(IReadOnlyList<RecipientRef> OnDuty, IReadOnlyList<RecipientRef> Fallback);
