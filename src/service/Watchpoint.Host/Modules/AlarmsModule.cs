using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Alarms;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Expressions;
using Watchpoint.Hosting;
using Watchpoint.Scheduling;

namespace Watchpoint.Host.Modules;

/// <summary>Alarms module (spec ALM, HST §5.2): rules, evaluation, lifecycle, live topic and the alarm endpoints.</summary>
public sealed class AlarmsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Alarms";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        services.TryAddSingleton<ICalendarProbe>(sp => sp.GetService<ICalendarService>() is { } calendars ? new SchedulingProbe(calendars) : NoCalendars.Instance);
        services.AddWatchpointExpressions();
        services.AddWatchpointAlarms();
        services.AddWatchpointAlarmsStorage();
        services.AddStartupTask<AlarmsStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapAlarmEndpoints();

    /// <summary>Phase <c>Configuration</c>: loads the rules once the schema migrations have run.</summary>
    private sealed class AlarmsStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Alarms: load rules";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Alarms.AlarmsModule.LoadAsync(services, ct);
    }

    private sealed class SchedulingProbe(ICalendarService calendars) : ICalendarProbe
    {
        public bool IsActive(string calendar, DateTimeOffset at) => calendars.IsActive(calendar, at);

        public bool Exists(string calendar) => calendars.Get(calendar).IsSuccess;
    }

    private sealed class NoCalendars : ICalendarProbe
    {
        public static readonly NoCalendars Instance = new();

        public bool IsActive(string calendar, DateTimeOffset at) => false;

        public bool Exists(string calendar) => false;
    }
}
