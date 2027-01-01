namespace Watchpoint.Scripting.Contracts;

/// <summary>The calendars of the site as scripts see them (spec SCR §7 <c>time.inSchedule</c>); the host adapts the scheduling module to it.</summary>
public interface IScriptCalendars
{
    /// <summary>Whether a calendar with the key exists.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether it exists.</returns>
    bool Exists(string key);

    /// <summary>Whether a calendar is active at a time.</summary>
    /// <param name="key">The key.</param>
    /// <param name="at">The time.</param>
    /// <returns>Whether it is active.</returns>
    bool IsActive(string key, DateTimeOffset at);
}
