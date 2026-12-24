using Watchpoint.Kernel.Results;

namespace Watchpoint.History.Contracts;

/// <summary>The time range a history request must give (spec HIS §7): history is never searched without one.</summary>
public static class HistoryRange
{
    /// <summary>The longest range in days, whatever the devices.</summary>
    public const int MaxDays = 31;

    /// <summary>The longest range in days of a query on given devices, which an index answers.</summary>
    public const int MaxDeviceDays = 366;

    /// <summary>Checks the range of a request.</summary>
    /// <param name="from">The inclusive start.</param>
    /// <param name="to">The exclusive end; it may be in the future.</param>
    /// <param name="now">The current time.</param>
    /// <param name="devices">Whether the request names its devices.</param>
    /// <returns>The error (<c>history.query.invalid</c> or <c>history.query.range_too_large</c> with the limit), or <see langword="null"/>.</returns>
    public static Error? Check(DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, bool devices)
    {
        if (from > now)
        {
            return HistoryErrors.InvalidQuery("from", "future");
        }

        if (to <= from)
        {
            return HistoryErrors.InvalidQuery("to", "range");
        }

        var max = devices ? MaxDeviceDays : MaxDays;
        return to - from > TimeSpan.FromDays(max) ? HistoryErrors.RangeTooLarge(max) : null;
    }
}
