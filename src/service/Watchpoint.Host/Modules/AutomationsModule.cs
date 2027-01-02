using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scheduling;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>Automations module (spec AUT, HST §5.2): flow documents, their checks, their publishing and the engine that runs them.</summary>
public sealed class AutomationsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Automations";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        Watchpoint.Automations.AutomationsModule.AddWatchpointAutomations(services);
        services.AddSingleton<IActiveCalendars, Calendars>();
        services.AddSingleton<IAutomationReports, Reports>();
        services.AddSingleton<Func<IVideoPictureService>>(sp => sp.GetRequiredService<IVideoPictureService>);
        services.AddSingleton<IAutomationEffects, AutomationEffects>();
        services.AddSingleton<IAlarmAutomations, AlarmStarts>();
        services.AddSingleton<IAutomationStarters, Starters>();
        services.AddSingleton<IAutomationHealthSource, Faults>();
        services.AddSingleton<IAutomationMaintenance>(sp => new Maintenance(sp.GetService<IMaintenanceStatus>(), sp.GetService<IMaintenanceService>(), sp.GetRequiredService<IRegistryReader>()));
        services.AddSingleton<IAutomationTimes, Times>();
        services.AddSingleton<ITriggerOwner, TimesOwner>();
        services.AddStartupTask<LoadTask>();
        services.AddStartupTask<StartTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapAutomationEndpoints();

    private sealed class Calendars(ICalendarService calendars) : IActiveCalendars
    {
        public bool IsActive(string calendar, DateTimeOffset at) => calendars.IsActive(calendar, at);
    }

    /// <summary>What alarms start (ALM §14): the reason is the change of the alarm and the action, so that the same one starts an automation once.</summary>
    private sealed class AlarmStarts(IAutomationStarts starts) : IAlarmAutomations
    {
        public Result Check(AutomationId automation, JsonElement? parameters, bool byHand, IDraftView? draft) => starts.Check(automation, parameters, byHand, draft);

        public bool May(UserId user, AutomationId automation, IDraftView? draft) => starts.May(user, automation, draft);

        public bool NeedsProof(AutomationId automation, IDraftView? draft) => starts.NeedsProof(automation, draft);

        public async Task<Result> StartAsync(AlarmAutomationStart start, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(start);
            var asked = await starts.StartAsync(new AutomationStart(start.Automation, start.Parameters, start.Identity, $"alarm|{start.Alarm.Value:N}|{start.On}|{start.Action}", start.At,
                start.RuleKey, start.Alarm, start.Cause) { Script = start.Script }, ct).ConfigureAwait(false);
            return asked.IsSuccess ? Result.Success() : Result.Failure(asked.Error);
        }
    }

    /// <summary>The rules and procedures of the alarms (ALM §12, §14), found when first asked for.</summary>
    private sealed class Starters(IServiceProvider services) : IAutomationStarters
    {
        public IReadOnlyList<AutomationStarter> StartersOf(AutomationId automation, IDraftView draft) =>
            [.. (services.GetService<IAlarmAutomationUses>()?.UsesOf(automation, draft) ?? []).Select(u => new AutomationStarter(u.By, u.Parameters, u.ByHand))];
    }

    /// <summary>The times of the automations as time triggers of SCH (AUT §6).</summary>
    private sealed class Times(ITimeTriggerService triggers) : IAutomationTimes
    {
        public const string Owner = "automations";

        public bool CanRead(AutomationTimes times) => times is not AutomationTimes.Cron cron || TimeTriggerService.IsCron(cron.Expression);

        public bool EverCome(AutomationTimes times) => TimeTriggerService.EverFires(SpecOf(times, null));

        // The last time that was missed: the automation decides whether it is too old, and shows it when it is.
        public IDisposable Register(string key, AutomationTimes times, string timeZone, Func<TimeCame, CancellationToken, ValueTask> came) =>
            triggers.Register(Owner, key, SpecOf(times, timeZone), MissedPolicy.FireLast, (fired, ct) => came(new TimeCame(fired.ScheduledAt, fired.LeftOut, fired.LeftOutSince), ct));

        private static TriggerSpec SpecOf(AutomationTimes times, string? timeZone) => times switch
        {
            AutomationTimes.Cron cron => new TriggerSpec.Cron(cron.Expression, timeZone),
            AutomationTimes.Calendar calendar => new TriggerSpec.CalendarEdge(calendar.Key,
                calendar.Edge switch { PeriodSide.Start => EdgeKind.Start, PeriodSide.End => EdgeKind.End, _ => EdgeKind.Both }),
            AutomationTimes.Sun sun => new TriggerSpec.Sun(sun.Event == SunSide.Sunrise ? SunEvent.Sunrise : SunEvent.Sunset, sun.Offset, null, new GeoPoint(sun.Latitude, sun.Longitude, null)),
            _ => throw new InvalidOperationException(times.GetType().Name),
        };
    }

    /// <summary>Also the automations another node took, and a new time zone of the site (spec SCH §5).</summary>
    private sealed class TimesOwner(IServiceProvider services) : ITriggerOwner
    {
        public string Owner => Times.Owner;

        public Task RegisterTriggersAsync(CancellationToken ct)
        {
            Watchpoint.Automations.AutomationsModule.RegisterTimes(services);
            return Task.CompletedTask;
        }
    }

    /// <summary>The system event about runs that were ended (AUT §7.1).</summary>
    private sealed class Reports(ISystemEventPublisher events) : IAutomationReports
    {
        public ValueTask RunsInterruptedAsync(int runs, IReadOnlyList<string> automations, CancellationToken ct) => events.PublishAsync("automations.runsInterrupted",
            new Dictionary<string, WpValue> { ["runs"] = WpValue.Int(runs), ["automations"] = WpValue.String(string.Join(", ", automations)) }, null, RecordOrigin.System, ct);

        public ValueTask RunNotResumedAsync(string automation, AutomationRunId run, int steps, string place, TimeSpan stood, CancellationToken ct) => events.PublishAsync("automations.runNotResumed",
            new Dictionary<string, WpValue>
            {
                ["automation"] = WpValue.String(automation),
                ["run"] = WpValue.String(run.Value.ToString("D")),
                ["steps"] = WpValue.Int(steps),
                ["next"] = WpValue.String(place),
                ["minutes"] = WpValue.Int((long)stood.TotalMinutes),
            }, null, RecordOrigin.System, ct);
    }

    /// <summary>The maintenance periods: they start automations (AUT §6) and pause them (AUT §7.5), those of the whole site or of a location the automation is in.</summary>
    private sealed class Maintenance : IAutomationMaintenance
    {
        private readonly IMaintenanceStatus? _status;
        private readonly IMaintenanceService? _periods;
        private readonly IRegistryReader _registry;

        public Maintenance(IMaintenanceStatus? status, IMaintenanceService? periods, IRegistryReader registry)
        {
            (_status, _periods, _registry) = (status, periods, registry);
            if (status is not null)
            {
                status.Changed += _ => Changed?.Invoke();
            }
        }

        public event Action? Changed;

        public async Task<IReadOnlyList<MaintenanceHappened>> RecentAsync(DateTimeOffset since, CancellationToken ct)
        {
            if (_status is null || _periods is null)
            {
                return [];
            }

            // By their start, the last ones first: a period that ended a moment ago can have started weeks before.
            var periods = await _periods.HistoryAsync(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, new PageRequest(PageRequest.MaxLimit), ct).ConfigureAwait(false);
            var active = _status.Active.Select(p => p.Id).ToHashSet();
            return [.. periods.Items.Where(p => p.IsActive == active.Contains(p.Id)).SelectMany(p => new[]
            {
                (Change: MaintenanceEdge.Started, At: (DateTimeOffset?)p.StartedAt, Period: p), (Change: MaintenanceEdge.Ended, At: p.EndedAt, Period: p),
            }).Where(c => c.At >= since).Select(c => new MaintenanceHappened(c.Period.Id, c.Change, c.At!.Value, c.Period.Scope.WholeSite ? [] : c.Period.Scope.Locations ?? []))];
        }

        public bool Pauses(LocationId? place)
        {
            var periods = _status?.Active.Where(p => p.PauseNonSafetyAutomations).ToList() ?? [];
            return periods.Count > 0 && (periods.Exists(p => p.Scope.WholeSite)
                || (place is { } at && _registry.GetAncestors(at).Select(l => l.Id).Append(at).Intersect(periods.SelectMany(p => p.Scope.Locations ?? [])).Any()));
        }
    }

    private sealed class Faults(IAutomationFaults faults) : IAutomationHealthSource
    {
        public AutomationFaultsSample Sample() => Of(faults.Find());

        private static AutomationFaultsSample Of(AutomationFaults found) => new(found.CannotRun, found.NotFirst);
    }

    /// <summary>Phase <c>Configuration</c>: loads the published automations once the schema migrations have run.</summary>
    private sealed class LoadTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Automations: load the published ones";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Automations.AutomationsModule.LoadAsync(services, ct);
    }

    /// <summary>Phase <c>Runtime</c>: the engine begins.</summary>
    private sealed class StartTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Runtime;

        public string Name => "Automations: run";

        public Task ExecuteAsync(CancellationToken ct)
        {
            Watchpoint.Automations.AutomationsModule.Start(services);
            return Task.CompletedTask;
        }
    }
}
