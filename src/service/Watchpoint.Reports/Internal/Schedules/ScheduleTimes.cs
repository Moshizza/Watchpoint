using Cronos;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Schedules;

/// <summary>When schedules are due (spec RPT §8).</summary>
internal sealed class ScheduleTimes(IOpeningHours? hours = null)
{
    /// <summary>The shortest time between two reports of a schedule.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromHours(1);

    /// <summary>How many times are looked at for <see cref="MinInterval"/>.</summary>
    private const int Checked = 100;

    /// <summary>What is wrong with a cron expression, or <see langword="null"/>.</summary>
    /// <param name="expression">The expression.</param>
    /// <param name="now">Now.</param>
    /// <returns><c>cron</c>, <c>never</c> or <c>too_often</c>.</returns>
    public static string? Problem(string expression, DateTimeOffset now)
    {
        if (!CronExpression.TryParse(expression, CronFormat.Standard, out var cron))
        {
            return "cron";
        }

        // In UTC: a change of the clock may bring two of them closer on one day of the year.
        if (cron.GetNextOccurrence(now, TimeZoneInfo.Utc) is not { } last)
        {
            return "never";
        }

        for (var i = 0; i < Checked && cron.GetNextOccurrence(last, TimeZoneInfo.Utc) is { } next; i++)
        {
            if (next - last < MinInterval)
            {
                return "too_often";
            }

            last = next;
        }

        return null;
    }

    /// <summary>The first time after another one.</summary>
    public DateTimeOffset? Next(ScheduleTrigger trigger, string timeZone, DateTimeOffset after) => trigger switch
    {
        CronTrigger cron => CronExpression.Parse(cron.Expression, CronFormat.Standard).GetNextOccurrence(after, TimeZoneInfo.FindSystemTimeZoneById(timeZone))?.ToUniversalTime(),
        CalendarTrigger edge => hours?.NextEdge(edge.Calendar, edge.Edge, after)?.ToUniversalTime(),
        _ => throw new InvalidOperationException(trigger.GetType().Name),
    };

    /// <summary>The last time in a range.</summary>
    /// <param name="trigger">The trigger.</param>
    /// <param name="timeZone">The time zone.</param>
    /// <param name="after">After this time.</param>
    /// <param name="until">Up to this time.</param>
    public DateTimeOffset? Latest(ScheduleTrigger trigger, string timeZone, DateTimeOffset after, DateTimeOffset until)
    {
        DateTimeOffset? latest = null;
        for (var at = Next(trigger, timeZone, after); at <= until; at = Next(trigger, timeZone, at.Value))
        {
            latest = at;
        }

        return latest;
    }
}
