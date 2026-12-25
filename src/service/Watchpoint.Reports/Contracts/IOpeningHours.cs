using Watchpoint.Kernel.Text;

namespace Watchpoint.Reports.Contracts;

/// <summary>A period.</summary>
/// <param name="From">Its start.</param>
/// <param name="To">Its end.</param>
public sealed record OpenPeriod(DateTimeOffset From, DateTimeOffset To);

/// <summary>A calendar to choose.</summary>
/// <param name="Key">Its key.</param>
/// <param name="Name">Its name.</param>
public sealed record ReportCalendar(string Key, LocalizedName Name);

/// <summary>The opening hours of the site: the calendars of SCH, given by the host.</summary>
public interface IOpeningHours
{
    /// <summary>Gets the calendars, to choose from.</summary>
    IReadOnlyList<ReportCalendar> Calendars { get; }

    /// <summary>The open periods of a calendar that touch a range.</summary>
    /// <param name="calendar">The key of the calendar.</param>
    /// <param name="after">The start of the range.</param>
    /// <param name="before">Its end.</param>
    /// <returns>The periods in order, or <see langword="null"/> when there is no such calendar.</returns>
    IReadOnlyList<OpenPeriod>? PeriodsOf(string calendar, DateTimeOffset after, DateTimeOffset before);

    /// <summary>When the next period of a calendar starts or ends.</summary>
    /// <param name="calendar">The key of the calendar.</param>
    /// <param name="edge">Which of the two.</param>
    /// <param name="after">After this time.</param>
    /// <returns>The time, or <see langword="null"/> when there is none or no such calendar.</returns>
    DateTimeOffset? NextEdge(string calendar, PeriodEdge edge, DateTimeOffset after);
}
