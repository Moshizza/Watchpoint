namespace Watchpoint.Reports.Contracts;

/// <summary>Whether the site uses schedules of reports (LIC §6).</summary>
public interface IReportSchedules
{
    /// <summary>Looks whether a schedule is switched on.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether.</returns>
    Task<bool> AnyEnabledAsync(CancellationToken ct);
}
