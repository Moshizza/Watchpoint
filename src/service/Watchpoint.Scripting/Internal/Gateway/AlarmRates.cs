using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>
/// How many alarms a script may raise (SCR §5). More are counted in the last open one of this minute that is at least as urgent, as those of automations are (AUT §7.7): an
/// urgent alarm is never hidden in a less urgent one. Without one they are raised, up to <see cref="Most"/>; after that the call is refused.
/// </summary>
internal sealed class AlarmRates(IAlarmQuery alarms, TimeProvider time, ILogger logger)
{
    /// <summary>The alarms of a script within a minute that are raised each on its own.</summary>
    public const int PerMinute = 20;

    /// <summary>The alarms within a minute that are raised at all.</summary>
    public const int Most = 2 * PerMinute;

    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Raises> _scripts = [];

    /// <summary>Decides about an alarm, and counts it as raised until <see cref="Ended"/> says otherwise: calls run side by side.</summary>
    /// <param name="script">The script.</param>
    /// <param name="key">Its key, for the log.</param>
    /// <param name="alarm">The alarm.</param>
    /// <returns>The alarm, perhaps with the one to count it in; or the limit.</returns>
    public Result<AutomationAlarm> Begin(Guid script, string key, AutomationAlarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        lock (_gate)
        {
            var now = time.GetUtcNow();
            foreach (var idle in _scripts.Where(s => s.Value.Alarms.TrueForAll(a => a.At <= now - _minute) && s.Value.Told <= now - _minute).Select(s => s.Key).ToList())
            {
                _scripts.Remove(idle);
            }

            if (!_scripts.TryGetValue(script, out var raises))
            {
                _scripts[script] = raises = new Raises();
            }

            raises.Alarms.RemoveAll(a => a.At <= now - _minute);
            if (raises.Alarms.Count < PerMinute)
            {
                raises.Alarms.Add((now, alarm));
                return alarm;
            }

            if (now - raises.Told >= _minute)
            {
                raises.Told = now;
                ScriptingLog.LimitBreached(logger, key, ScriptErrors.LimitAlarms);
            }

            if (raises.Alarms.FindLast(a => a.Alarm.Priority <= alarm.Priority && alarms.Get(a.Alarm.Id).TryGetValue(out var open, out _) && open.IsOpen).Alarm is { } last)
            {
                return alarm with { CountedIn = last.Id, CountedInDevice = last.Device };
            }

            if (raises.Alarms.Count >= Most)
            {
                return Error.Create(ErrorKind.TooManyRequests, ScriptErrors.LimitAlarms, ("max", Most));
            }

            raises.Alarms.Add((now, alarm));
            return alarm;
        }
    }

    /// <summary>What became of it.</summary>
    /// <param name="script">The script.</param>
    /// <param name="alarm">The alarm, as <see cref="Begin"/> gave it.</param>
    /// <param name="shown">The alarm it is in now; <see langword="null"/>: it was refused.</param>
    public void Ended(Guid script, AutomationAlarm alarm, AlarmId? shown)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        lock (_gate)
        {
            if (!_scripts.TryGetValue(script, out var raises))
            {
                return;
            }

            if (shown is null)
            {
                raises.Alarms.RemoveAll(a => a.Alarm.Id == alarm.Id);
            }
            else if (shown == alarm.Id && alarm.CountedIn is not null)
            {
                // The one to count it in was closed at that moment.
                raises.Alarms.Add((time.GetUtcNow(), alarm));
            }
        }
    }

    private sealed class Raises
    {
        public List<(DateTimeOffset At, AutomationAlarm Alarm)> Alarms { get; } = [];

        public DateTimeOffset Told { get; set; }
    }
}
