using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;

namespace Watchpoint.Scripting.Internal.Triggers;

/// <summary>Starts handlers at their times (SCR §8). The times of the scripts that run on this node are registered with the clock of the site; a script that runs elsewhere has none here.</summary>
internal sealed class ScheduleTriggers : IDisposable
{
    public const string Kind = "schedule";

    private readonly TriggerTable _table;
    private readonly TriggerCalls _calls;
    private readonly IScriptTimes _times;
    private readonly IScriptCalendars _calendars;
    private readonly SiteZone _zone;
    private readonly ILogger<ScheduleTriggers> _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid ScriptId, ScriptTimes When), IDisposable?> _registered = [];
    private bool _disposed;

    /// <summary>Follows what the scripts of this node listen to.</summary>
    public ScheduleTriggers(TriggerTable table, TriggerCalls calls, IScriptTimes times, IScriptCalendars calendars, SiteZone zone, ILogger<ScheduleTriggers> logger)
    {
        (_table, _calls, _times, _calendars, _zone, _logger) = (table, calls, times, calendars, zone, logger);
        _table.Replaced += Register;
    }

    /// <summary>Registers what is new or different, also after another time zone of the site, and takes back what is gone.</summary>
    public void Register()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var wanted = _table.Current.Of(Kind, string.Empty).GroupBy(l => (l.Script.ScriptId, When: WhenOf(l))).ToDictionary(g => g.Key, g => g.First().Script);
            foreach (var gone in _registered.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
            {
                _registered[gone]?.Dispose();
                _registered.Remove(gone);
            }

            foreach (var (key, script) in wanted.Where(w => !_registered.ContainsKey(w.Key)))
            {
                var refusal = _times.Refusal(key.When);
                if (refusal is not null)
                {
                    ScriptingLog.TriggerRefused(_logger, script.Key, script.Version, Kind, refusal);
                }
                else if (key.When is ScriptTimes.Calendar calendar && !_calendars.Exists(calendar.Key))
                {
                    // It is registered all the same: the clock follows the calendars.
                    ScriptingLog.TriggerNamesNothing(_logger, script.Key, script.Version, Kind, $"there is no calendar {calendar.Key}");
                }

                _registered[key] = refusal is null ? _times.Register(KeyOf(key.ScriptId, key.When), key.When, at => Came(key.ScriptId, key.When, at)) : null;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _table.Replaced -= Register;
        lock (_gate)
        {
            _disposed = true;
            foreach (var registration in _registered.Values)
            {
                registration?.Dispose();
            }

            _registered.Clear();
        }
    }

    /// <summary>A time has come: it starts the handlers of the version that runs now.</summary>
    private void Came(Guid script, ScriptTimes when, DateTimeOffset at)
    {
        foreach (var listener in _table.Current.Of(Kind, string.Empty).Where(l => l.Script.ScriptId == script && WhenOf(l) == when))
        {
            var edge = when is not ScriptTimes.Calendar calendar ? null
                : calendar.Edge != "both" ? calendar.Edge
                : _calendars.Exists(calendar.Key) && _calendars.IsActive(calendar.Key, at.AddSeconds(1)) ? "start" : "end";
            _calls.Start(listener, ScriptJson.Write(new ScriptScheduleTick(at, edge)), at, depth: 1);
        }
    }

    /// <summary>
    /// Under this the clock keeps which times have fired. It is made of the schedule, not of the handler: a version whose handlers stand in another order goes on where the one
    /// before was, and another schedule begins without a past.
    /// </summary>
    private static string KeyOf(Guid script, ScriptTimes when)
    {
        var schedule = when switch
        {
            ScriptTimes.Cron cron => "cron " + cron.Expression,
            ScriptTimes.Calendar calendar => $"calendar {calendar.Key} {calendar.Edge}",
            _ => throw new InvalidOperationException(when.GetType().Name),
        };
        return script.ToString("D") + "/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(schedule)))[..32];
    }

    private ScriptTimes WhenOf(Listener listener) => listener.Member("cron") is { } cron
        ? new ScriptTimes.Cron(cron.GetString()!, _zone.Now.Id)
        : new ScriptTimes.Calendar(listener.Member("calendar")!.Value.GetString()!, listener.Member("edge")!.Value.GetString()!);
}
