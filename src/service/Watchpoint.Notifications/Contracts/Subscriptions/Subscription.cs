using Watchpoint.Kernel.Ids;

namespace Watchpoint.Notifications.Contracts.Subscriptions;

/// <summary>What a subscription matches (spec NOT §4.1); empty lists match everything.</summary>
/// <param name="MinPriority">The least urgent priority matched.</param>
/// <param name="Locations">Location subtrees.</param>
/// <param name="Categories">Categories.</param>
/// <param name="DeviceTypes">Device types.</param>
public sealed record SubscriptionFilter(NotificationPriority MinPriority, IReadOnlyList<LocationId> Locations, IReadOnlyList<string> Categories, IReadOnlyList<string> DeviceTypes)
{
    /// <summary>Gets a filter matching everything.</summary>
    public static SubscriptionFilter All { get; } = new(NotificationPriority.Low, [], [], []);
}

/// <summary>A user's subscription to notification kinds (spec NOT §4.1).</summary>
/// <param name="Id">The subscription.</param>
/// <param name="User">The subscriber.</param>
/// <param name="Kinds">The kinds.</param>
/// <param name="Filter">The filter.</param>
/// <param name="Channels">The channels.</param>
/// <param name="QuietCalendar">The SCH calendar of quiet hours; <see langword="null"/> uses the user's default.</param>
/// <param name="Enabled">Whether it is active.</param>
public sealed record Subscription(SubscriptionId Id, UserId User, IReadOnlyList<NotificationKind> Kinds, SubscriptionFilter Filter,
    IReadOnlyList<ChannelKind> Channels, string? QuietCalendar, bool Enabled);
