using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Automations.Internal.Triggers;

/// <summary>
/// Starts automations at their times (spec AUT §6). The node that fires the time triggers of the site writes the request into <c>WP_AUT</c>; the id of the run comes
/// from the automation and the planned time, so that a second node that fires the same time again asks for the same run. What no node fired in time is asked for all
/// the same: the engine lets go of it when it is too old, and the list of runs shows it.
/// </summary>
internal sealed class ScheduleTriggers : IDisposable
{
    private readonly IAutomationTimes _times;
    private readonly AutomationCatalog _catalog;
    private readonly RunStore _runs;
    private readonly RunJournal _journal;
    private readonly IActiveCalendars _calendars;
    private readonly SiteZone _zone;
    private readonly ILogger<ScheduleTriggers> _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<AutomationId, (AutomationTimes Times, string Zone, IDisposable Registration)> _registered = [];
    private bool _disposed;

    /// <summary>Follows the published automations.</summary>
    /// <param name="times">The clock of the site.</param>
    /// <param name="catalog">The automations in force.</param>
    /// <param name="runs">The runs.</param>
    /// <param name="journal">Their log.</param>
    /// <param name="calendars">The calendars.</param>
    /// <param name="zone">The time zone of the site.</param>
    /// <param name="logger">The logger.</param>
    public ScheduleTriggers(IAutomationTimes times, AutomationCatalog catalog, RunStore runs, RunJournal journal, IActiveCalendars calendars, SiteZone zone,
        ILogger<ScheduleTriggers> logger)
    {
        (_times, _catalog, _runs, _journal, _calendars, _zone, _logger) = (times, catalog, runs, journal, calendars, zone, logger);
        _catalog.Loaded += Register;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _catalog.Loaded -= Register;
        lock (_gate)
        {
            _disposed = true;
            foreach (var (_, _, registration) in _registered.Values)
            {
                registration.Dispose();
            }

            _registered.Clear();
        }
    }

    /// <summary>Registers what is new or different, also after another time zone, and takes back what is off or gone.</summary>
    public void Register()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var zone = _zone.Now.Id;
            var wanted = _catalog.All.Values.Where(a => a.Compiled?.Automation is { Enabled: true, Trigger: Trigger.Schedule })
                .ToDictionary(a => a.Id, a => ((Trigger.Schedule)a.Compiled!.Automation.Trigger).When);
            foreach (var (id, known) in _registered.Where(r => r.Value.Zone != zone || wanted.GetValueOrDefault(r.Key) != r.Value.Times).ToList())
            {
                known.Registration.Dispose();
                _registered.Remove(id);
            }

            foreach (var (id, times) in wanted.Where(w => !_registered.ContainsKey(w.Key)))
            {
                _registered[id] = (times, zone, _times.Register(id.Value.ToString("D"), times, zone, (came, ct) => new ValueTask(StartAsync(id, came, ct))));
            }
        }
    }

    private async Task StartAsync(AutomationId id, TimeCame came, CancellationToken ct)
    {
        // To the second: two nodes that work out a sunset say the same.
        var at = DateTimeOffset.FromUnixTimeSeconds(came.At.ToUnixTimeSeconds());
        if (_catalog.All.GetValueOrDefault(id) is not { Compiled.Automation: { Enabled: true, Trigger: Trigger.Schedule schedule } automation } live || at < live.PublishedAt)
        {
            // It was off, or had other times, at that time.
            return;
        }

        if (came is { LeftOut: > 0, LeftOutSince: { } since } && since >= live.PublishedAt)
        {
            AutomationsLog.StartsLeftOut(_logger, automation.Key, came.LeftOut, since, at);
        }

        Dictionary<string, WpValue> values = new(StringComparer.Ordinal) { ["time"] = WpValue.Timestamp(at) };
        if (schedule.When is AutomationTimes.Calendar calendar)
        {
            values["edge"] = WpValue.String(_calendars.IsActive(calendar.Key, at.AddSeconds(1)) ? "start" : "end");
        }

        var run = AutomationRecords.RunOf(id, "schedule", at);
        await _journal.CatchUpAsync(ct).ConfigureAwait(false);
        if (!_runs.Knows(run))
        {
            await _journal.AskAsync(run, new StartRequestedBody(id, live.Version, at, values), ct).ConfigureAwait(false);
        }
    }
}
