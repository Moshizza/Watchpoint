using Watchpoint.Hosting;
using Watchpoint.Scheduling;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Scheduling module (spec SCH, HST §5.2): calendars and time triggers. Registered before <c>Alarms</c> and <c>Rights</c>,
/// whose calendar adapters (<c>ICalendarProbe</c>, <c>IRightsCalendars</c>) resolve <see cref="ICalendarService"/> when present.
/// Minimal composition for now: calendars and trigger state are held in memory; the <c>wp_scheduling</c> tables and the
/// calendar endpoints (SCH §6, §7) come with their task.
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
    }
}
