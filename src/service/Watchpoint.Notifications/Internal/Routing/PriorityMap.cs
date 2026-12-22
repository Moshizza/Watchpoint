using Watchpoint.Notifications.Contracts;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>Maps alarm priorities (1 most urgent … 1000) to notification priorities and to the default band names of ALM.</summary>
internal static class PriorityMap
{
    public static NotificationPriority FromAlarm(int priority) => priority switch
    {
        < 100 => NotificationPriority.Critical,
        < 300 => NotificationPriority.High,
        < 600 => NotificationPriority.Normal,
        _ => NotificationPriority.Low,
    };

    public static string Band(int priority) => priority switch
    {
        < 100 => "critical",
        < 300 => "high",
        < 600 => "medium",
        < 900 => "low",
        _ => "info",
    };
}
