namespace Watchpoint.Notifications.Contracts;

/// <summary>What the health dashboard shows of the notifications (spec NOT §7, HLT §5).</summary>
public interface INotificationStatistics
{
    /// <summary>Counts the messages about alarms that reached nobody.</summary>
    /// <param name="since">The oldest message counted.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>How many, and when the latest was.</returns>
    Task<UnreachedNotifications> UnreachedAsync(DateTimeOffset since, CancellationToken ct);
}

/// <summary>Messages about alarms that reached nobody.</summary>
/// <param name="Count">How many.</param>
/// <param name="Latest">When the latest was asked for; <see langword="null"/> when there is none.</param>
public sealed record UnreachedNotifications(int Count, DateTimeOffset? Latest);
