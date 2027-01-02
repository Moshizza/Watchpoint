using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Alarms;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Expressions;
using Watchpoint.Hosting;
using Watchpoint.Integrations.Contracts;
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
        services.TryAddSingleton<IAlarmAuthorizer, RightsAlarmAuthorizer>();
        services.AddWatchpointExpressions();
        services.AddWatchpointAlarms(notifyMaxAge: context.Configuration.GetValue<TimeSpan?>("Alarms:NotifyMaxAge"));
        services.AddWatchpointAlarmsStorage();
        services.AddSingleton<IAlarmRuleTemplateSource>(sp => new PackageRuleTemplates(sp.GetService<IPackageCatalog>()));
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

    private sealed class SchedulingProbe : ICalendarProbe
    {
        private readonly ICalendarService _calendars;

        public SchedulingProbe(ICalendarService calendars)
        {
            _calendars = calendars;
            _calendars.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler? Changed;

        public bool IsActive(string calendar, DateTimeOffset at) => _calendars.IsActive(calendar, at);

        public bool Exists(string calendar) => _calendars.Get(calendar).IsSuccess;
    }

    private sealed class NoCalendars : ICalendarProbe
    {
        public static readonly NoCalendars Instance = new();

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public bool IsActive(string calendar, DateTimeOffset at) => false;

        public bool Exists(string calendar) => false;
    }
}
