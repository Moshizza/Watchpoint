namespace Watchpoint.Automations.Contracts;

/// <summary>The calendars as the expressions of automations ask for them (<c>inSchedule</c>); the host connects them to the scheduling module.</summary>
public interface IActiveCalendars
{
    /// <summary>Whether a calendar is active.</summary>
    /// <param name="calendar">Its key.</param>
    /// <param name="at">The time.</param>
    /// <returns>Whether it is; <see langword="false"/> for a calendar that does not exist.</returns>
    bool IsActive(string calendar, DateTimeOffset at);
}
