namespace Watchpoint.Reports.Contracts;

/// <summary>A schedule is due.</summary>
/// <param name="ScheduledAt">The time of its trigger.</param>
/// <param name="FiredAt">Now.</param>
/// <param name="CatchUp">Whether this and maybe later times were missed: it comes once for all of them, with the first.</param>
public sealed record ScheduleDue(DateTimeOffset ScheduledAt, DateTimeOffset FiredAt, bool CatchUp);

/// <summary>The time triggers of SCH, given by the host. They fire on one node, and what was missed once.</summary>
public interface IScheduleTriggers
{
    /// <summary>Registers a trigger; one with the same key is replaced.</summary>
    /// <param name="key">Its key, the same after a restart.</param>
    /// <param name="trigger">When.</param>
    /// <param name="timeZone">The time zone of a cron expression.</param>
    /// <param name="due">Called when it is due, until it succeeds; the same time may come more than once.</param>
    /// <returns>Removes the trigger when disposed.</returns>
    IDisposable Register(string key, ScheduleTrigger trigger, string timeZone, Func<ScheduleDue, CancellationToken, ValueTask> due);
}
