namespace Watchpoint.Reports.Contracts;

/// <summary>Whether the licence pauses the schedules (spec LIC §10), given by the host. A report made by hand goes on.</summary>
public interface ISchedulePause
{
    /// <summary>Gets a value indicating whether no schedule makes reports now.</summary>
    bool Paused { get; }
}
