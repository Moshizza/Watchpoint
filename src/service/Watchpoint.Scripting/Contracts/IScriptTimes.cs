namespace Watchpoint.Scripting.Contracts;

/// <summary>The clock of the site for the schedules of scripts (spec SCR §8); the host adapts the scheduling module to it. It fires on the node that runs the scripts.</summary>
public interface IScriptTimes
{
    /// <summary>Why a time never comes; <see langword="null"/> when it does.</summary>
    /// <param name="times">The time.</param>
    /// <returns>A few words for the log.</returns>
    string? Refusal(ScriptTimes times);

    /// <summary>Calls back whenever the time has come, until the registration is disposed.</summary>
    /// <param name="key">Names the registration, the same after a restart and on every node: a time that came is not told again.</param>
    /// <param name="times">The time.</param>
    /// <param name="came">Called with the planned time.</param>
    /// <returns>The registration.</returns>
    IDisposable Register(string key, ScriptTimes times, Action<DateTimeOffset> came);
}

/// <summary>When something begins.</summary>
public abstract record ScriptTimes
{
    /// <summary>At times of the clock.</summary>
    /// <param name="Expression">A cron expression with five fields.</param>
    /// <param name="TimeZone">The time zone it is read in.</param>
    public sealed record Cron(string Expression, string TimeZone) : ScriptTimes;

    /// <summary>When a calendar starts, ends, or both.</summary>
    /// <param name="Key">The key of the calendar.</param>
    /// <param name="Edge"><c>start</c>, <c>end</c> or <c>both</c>.</param>
    public sealed record Calendar(string Key, string Edge) : ScriptTimes;
}
