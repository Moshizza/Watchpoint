using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Hosting;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scheduling;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Scheduling module (spec SCH, HST §5.2): calendars and time triggers. Registered before <c>Alarms</c> and <c>Rights</c>,
/// whose calendar adapters (<c>ICalendarProbe</c>, <c>IRightsCalendars</c>) resolve <see cref="ICalendarService"/> when present.
/// Calendars and holiday sets are stored in <c>wp_scheduling</c> and published by the configuration module (CFG §4); the last
/// fire times of the triggers are stored there too, and the calendar endpoints (SCH §7) come with their task.
/// </summary>
public sealed class SchedulingModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Scheduling";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        services.AddScheduling();
        services.AddSchedulingStorage();
        services.Replace(ServiceDescriptor.Singleton<ITriggerDispatcher, SideEffectTriggerDispatcher>());
        services.AddStartupTask<SiteZoneStartupTask>();
        services.AddStartupTask<SchedulingStartupTask>();
        services.AddStartupTask<TriggersStartupTask>();
    }

    /// <summary>
    /// Phase <c>Configuration</c>, the registry is loaded: calendars without a time zone of their own follow that of the site (spec SCH §3),
    /// also when another node publishes it; what waits for them (triggers, rules, rights) learns it as any change of a calendar.
    /// </summary>
    private sealed class SiteZoneStartupTask(CalendarService calendars, IRegistryReader registry) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public int Order => -11;

        public string Name => "Scheduling: time zone of the site";

        public Task ExecuteAsync(CancellationToken ct)
        {
            registry.Changed += (_, _) => Follow();
            Follow();
            return Task.CompletedTask;
        }

        private void Follow() => calendars.SiteTimeZone = registry.Site.DefaultTimezone;
    }

    /// <summary>Phase <c>Configuration</c>: loads the calendars once the schema migrations have run, before the rules and grants that use them.</summary>
    private sealed class SchedulingStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public int Order => -10;

        public string Name => "Scheduling: load calendars";

        public Task ExecuteAsync(CancellationToken ct) => services.LoadSchedulingAsync(ct);
    }

    /// <summary>Last of the phase <c>Runtime</c>: the modules whose triggers may be overdue are ready.</summary>
    private sealed class TriggersStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Runtime;

        public int Order => 1000;

        public string Name => "Scheduling: time triggers";

        public Task ExecuteAsync(CancellationToken ct)
        {
            services.StartTimeTriggers();
            return Task.CompletedTask;
        }
    }
}
