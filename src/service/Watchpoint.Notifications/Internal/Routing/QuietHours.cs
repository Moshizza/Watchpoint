using Watchpoint.Notifications.Contracts;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>What quiet hours do to a message (spec NOT §4.2).</summary>
/// <param name="Deliver">Whether to deliver.</param>
/// <param name="NotBefore">When to deliver, if delayed to the end of the quiet period.</param>
internal sealed record QuietDecision(bool Deliver, DateTimeOffset? NotBefore)
{
    public static QuietDecision Now { get; } = new(true, null);

    public static QuietDecision Drop { get; } = new(false, null);
}

/// <summary>
/// Quiet hours (spec NOT §4.2): while the recipient's calendar is active only Critical is delivered; others are dropped, or delayed to the
/// end of the quiet period when the user chose "deliver later" (default: drop for alarm kinds, delay for report kinds).
/// </summary>
/// <param name="calendar">The calendars.</param>
internal sealed class QuietHours(IQuietHoursCalendar? calendar)
{
    public QuietDecision Decide(string? calendarKey, bool? deliverLater, NotificationKind kind, NotificationPriority priority, DateTimeOffset now)
    {
        if (calendar is null || calendarKey is null || priority == NotificationPriority.Critical || !calendar.IsActive(calendarKey, now))
        {
            return QuietDecision.Now;
        }

        if (!(deliverLater ?? kind.DelayedByDefault))
        {
            return QuietDecision.Drop;
        }

        var end = calendar.NextTransition(calendarKey, now);
        return end is { } e && e > now ? new QuietDecision(true, e) : QuietDecision.Drop;
    }
}
