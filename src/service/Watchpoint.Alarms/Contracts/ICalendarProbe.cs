namespace Watchpoint.Alarms.Contracts;

/// <summary>The calendars as the alarm rules see them (spec ALM §4.1 <c>ActiveCalendar</c>, <c>PriorityByCalendar</c>, <c>inSchedule</c>); the host adapts the scheduling module to it.</summary>
public interface ICalendarProbe
{
    /// <summary>Raised when a calendar is added, changed or removed.</summary>
    event EventHandler? Changed;

    /// <summary>Whether a calendar is active at a time.</summary>
    /// <param name="calendar">The calendar key.</param>
    /// <param name="at">The time.</param>
    /// <returns>Whether it is active.</returns>
    bool IsActive(string calendar, DateTimeOffset at);

    /// <summary>Whether a calendar with the key exists.</summary>
    /// <param name="calendar">The calendar key.</param>
    /// <returns>Whether it exists.</returns>
    bool Exists(string calendar);
}
