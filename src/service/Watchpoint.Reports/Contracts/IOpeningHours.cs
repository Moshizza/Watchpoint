namespace Watchpoint.Reports.Contracts;

/// <summary>A period.</summary>
/// <param name="From">Its start.</param>
/// <param name="To">Its end.</param>
public sealed record OpenPeriod(DateTimeOffset From, DateTimeOffset To);

/// <summary>The opening hours of the site: the calendars of SCH, given by the host.</summary>
public interface IOpeningHours
{
    /// <summary>The open periods of a calendar that touch a range.</summary>
    /// <param name="calendar">The key of the calendar.</param>
    /// <param name="after">The start of the range.</param>
    /// <param name="before">Its end.</param>
    /// <returns>The periods in order, or <see langword="null"/> when there is no such calendar.</returns>
    IReadOnlyList<OpenPeriod>? PeriodsOf(string calendar, DateTimeOffset after, DateTimeOffset before);
}
