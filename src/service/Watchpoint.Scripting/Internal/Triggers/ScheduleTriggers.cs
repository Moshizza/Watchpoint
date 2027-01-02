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
    private readonly Dictionary<string, (ScriptTimes When, IDisposable? Registration)> _registered = new(StringComparer.Ordinal);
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

            var wanted = _table.Current.Of(Kind, string.Empty).ToDictionary(KeyOf, StringComparer.Ordinal);
            foreach (var (key, known) in _registered.Where(r => !wanted.TryGetValue(r.Key, out var now) || WhenOf(now) != r.Value.When).ToList())
            {
                known.Registration?.Dispose();
                _registered.Remove(key);
            }

            foreach (var (key, listener) in wanted.Where(w => !_registered.ContainsKey(w.Key)))
            {
                var when = WhenOf(listener);
                var refusal = _times.Refusal(when);
                if (refusal is not null)
                {
                    ScriptingLog.TriggerRefused(_logger, listener.Script.Key, listener.Script.Version, Kind, refusal);
                }
                else if (when is ScriptTimes.Calendar calendar && !_calendars.Exists(calendar.Key))
                {
                    // It is registered all the same: the clock follows the calendars.
                    ScriptingLog.TriggerNamesNothing(_logger, listener.Script.Key, listener.Script.Version, Kind, $"there is no calendar {calendar.Key}");
                }

                _registered[key] = (when, refusal is null ? _times.Register(key, when, at => Came(key, at)) : null);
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
            foreach (var (_, registration) in _registered.Values)
            {
                registration?.Dispose();
            }

            _registered.Clear();
        }
    }

    /// <summary>A time has come for the version that runs now.</summary>
    private void Came(string key, DateTimeOffset at)
    {
        if (_table.Current.Of(Kind, string.Empty).FirstOrDefault(l => KeyOf(l) == key) is { } listener)
        {
            var edge = WhenOf(listener) is ScriptTimes.Calendar calendar ? _calendars.IsActive(calendar.Key, at.AddSeconds(1)) ? "start" : "end" : null;
            _calls.Start(listener, ScriptJson.Write(new ScriptScheduleTick(at, edge)), at, depth: 1);
        }
    }

    private static string KeyOf(Listener listener) => listener.Script.ScriptId.ToString("D") + "/" + listener.Handler;

    private ScriptTimes WhenOf(Listener listener) => listener.Member("cron") is { } cron
        ? new ScriptTimes.Cron(cron.GetString()!, _zone.Now.Id)
        : new ScriptTimes.Calendar(listener.Member("calendar")!.Value.GetString()!, listener.Member("edge")!.Value.GetString()!);
}
