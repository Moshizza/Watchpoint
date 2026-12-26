namespace Watchpoint.Automations.Contracts;

/// <summary>The clock of the site as the automations need it (spec AUT §6); the host connects it to the time triggers (SCH §5).</summary>
public interface IAutomationTimes
{
    /// <summary>Whether times can be read: a cron expression has five fields that make sense.</summary>
    /// <param name="times">The times.</param>
    /// <returns>Whether they can.</returns>
    bool CanRead(AutomationTimes times);

    /// <summary>Whether times that can be read come at all: there is no 30 February, and no sunrise at a pole.</summary>
    /// <param name="times">The times.</param>
    /// <returns>Whether they do.</returns>
    bool EverCome(AutomationTimes times);

    /// <summary>
    /// Says when a time has come, on the one node of the site that does so. After a stop, or when another node takes over, it says the last time that was missed,
    /// however old it is; the same time can be said twice.
    /// </summary>
    /// <param name="key">What stays the same over restarts; registered again, the later one counts.</param>
    /// <param name="times">The times.</param>
    /// <param name="timeZone">The time zone (IANA) of a cron expression.</param>
    /// <param name="came">Called when a time has come, and again when it fails.</param>
    /// <returns>Ends it.</returns>
    IDisposable Register(string key, AutomationTimes times, string timeZone, Func<TimeCame, CancellationToken, ValueTask> came);
}

/// <summary>The times an automation starts at.</summary>
public abstract record AutomationTimes
{
    private AutomationTimes()
    {
    }

    /// <summary>The times of a cron expression, in the time zone of the site.</summary>
    /// <param name="Expression">Minute, hour, day, month, weekday.</param>
    public sealed record Cron(string Expression) : AutomationTimes;

    /// <summary>The beginning or the end of the periods of a calendar.</summary>
    /// <param name="Key">The calendar.</param>
    /// <param name="Edge">Which of the two.</param>
    public sealed record Calendar(string Key, PeriodSide Edge) : AutomationTimes;

    /// <summary>Sunrise or sunset.</summary>
    /// <param name="Event">Which of the two.</param>
    /// <param name="Offset">How much later; negative: earlier.</param>
    /// <param name="Latitude">The latitude in degrees.</param>
    /// <param name="Longitude">The longitude in degrees.</param>
    public sealed record Sun(SunSide Event, TimeSpan Offset, double Latitude, double Longitude) : AutomationTimes;
}

/// <summary>The two ends of a period.</summary>
public enum PeriodSide
{
    /// <summary>Its beginning.</summary>
    Start,

    /// <summary>Its end.</summary>
    End,

    /// <summary>Both.</summary>
    Both,
}

/// <summary>What the sun does.</summary>
public enum SunSide
{
    /// <summary>It rises.</summary>
    Sunrise,

    /// <summary>It sets.</summary>
    Sunset,
}

/// <summary>A time has come.</summary>
/// <param name="At">The time as planned.</param>
/// <param name="LeftOut">How many times before it nobody was there to say.</param>
/// <param name="LeftOutSince">The first of those.</param>
public sealed record TimeCame(DateTimeOffset At, int LeftOut = 0, DateTimeOffset? LeftOutSince = null);
