using Watchpoint.Kernel.Time;

namespace Watchpoint.Licensing.Internal.Enforcement;

/// <summary>A restricted site shows the last seven days of its history (spec LIC §10); an open alarm is never cut.</summary>
internal sealed class HistoryWindowGuard(LicenceGuard guard, TimeProvider time) : IHistoryWindow
{
    /// <summary>Seven days, and an hour so that "the last 7 days" of a client whose clock differs a little is answered.</summary>
    public static readonly TimeSpan Shown = TimeSpan.FromDays(7) + TimeSpan.FromHours(1);

    public DateTimeOffset? OldestShown => guard.Closed ? time.GetUtcNow() - Shown : null;
}
