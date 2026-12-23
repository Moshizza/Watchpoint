using Watchpoint.Hosting;
using Watchpoint.Scheduling;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Scheduling module (spec SCH, HST §5.2): calendars and time triggers. Registered before <c>Alarms</c> and <c>Rights</c>,
/// whose calendar adapters (<c>ICalendarProbe</c>, <c>IRightsCalendars</c>) resolve <see cref="ICalendarService"/> when present.
/// Calendars and holiday sets are stored in <c>wp_scheduling</c> and published by the configuration module (CFG §4); the trigger
/// state is still in memory, and the calendar endpoints (SCH §7) come with their task.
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
        services.AddStartupTask<SchedulingStartupTask>();
    }

    /// <summary>Phase <c>Configuration</c>: loads the calendars once the schema migrations have run, before the rules and grants that use them.</summary>
    private sealed class SchedulingStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public int Order => -10;

        public string Name => "Scheduling: load calendars";

        public Task ExecuteAsync(CancellationToken ct) => services.LoadSchedulingAsync(ct);
    }
}
