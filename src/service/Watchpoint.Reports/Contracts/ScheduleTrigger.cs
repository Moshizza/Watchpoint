using System.Text.Json.Serialization;

namespace Watchpoint.Reports.Contracts;

/// <summary>When a schedule makes its report (spec RPT §8).</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(CronTrigger), "cron")]
[JsonDerivedType(typeof(CalendarTrigger), "calendar")]
public abstract record ScheduleTrigger;

/// <summary>At times of the clock.</summary>
/// <param name="Expression">A cron expression with 5 fields, in the time zone of the schedule.</param>
public sealed record CronTrigger(string Expression) : ScheduleTrigger;

/// <summary>When a period of a calendar starts or ends, such as a shift.</summary>
/// <param name="Calendar">The key of the calendar.</param>
/// <param name="Edge">Which of the two.</param>
public sealed record CalendarTrigger(string Calendar, PeriodEdge Edge) : ScheduleTrigger;

/// <summary>An edge of a period.</summary>
public enum PeriodEdge
{
    /// <summary>Its start.</summary>
    Start,

    /// <summary>Its end.</summary>
    End,
}
