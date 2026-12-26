using Watchpoint.Automations.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scheduling;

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
        services.AddSingleton<IAutomationEffects, AutomationEffects>();
        services.AddSingleton<IAutomationHealthSource, Faults>();
        services.AddSingleton<IAutomationMaintenance>(sp => new Maintenance(sp.GetService<IMaintenanceStatus>(), sp.GetRequiredService<IRegistryReader>()));
        services.AddStartupTask<LoadTask>();
        services.AddStartupTask<StartTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapAutomationEndpoints();

    private sealed class Calendars(ICalendarService calendars) : IActiveCalendars
    {
        public bool IsActive(string calendar, DateTimeOffset at) => calendars.IsActive(calendar, at);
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

    /// <summary>The maintenance periods that pause automations (AUT §7.5): of the whole site, or of a location the automation is in.</summary>
    private sealed class Maintenance(IMaintenanceStatus? status, IRegistryReader registry) : IAutomationMaintenance
    {
        public bool Pauses(LocationId? place)
        {
            var periods = status?.Active.Where(p => p.PauseNonSafetyAutomations).ToList() ?? [];
            return periods.Count > 0 && (periods.Exists(p => p.Scope.WholeSite)
                || (place is { } at && registry.GetAncestors(at).Select(l => l.Id).Append(at).Intersect(periods.SelectMany(p => p.Scope.Locations ?? [])).Any()));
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
