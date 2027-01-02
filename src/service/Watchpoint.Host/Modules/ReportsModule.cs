using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Reports;
using Watchpoint.Reports.Contracts;
using Watchpoint.Scheduling;

namespace Watchpoint.Host.Modules;

/// <summary>Reports module (spec RPT, HST §5.2): templates, data sources, execution and rendering.</summary>
public sealed class ReportsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Reports";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        services.TryAddSingleton<IOpeningHours>(sp => new SchedulingOpeningHours(sp.GetService<ICalendarService>()));
        if (services.Any(d => d.ServiceType == typeof(ITimeTriggerService)))
        {
            services.AddSingleton<IScheduleTriggers>(sp => new SchedulingTriggers(sp.GetRequiredService<ITimeTriggerService>()));
            services.AddSingleton<ITriggerOwner, ScheduleOwner>();
        }

        services.TryAddSingleton<ISchedulePause>(sp => new LicencePause(sp.GetService<ILicenceGate>()));
        services.AddSingleton<IOptionUsage, Use>();
        services.AddWatchpointReports(NodeId.From(context.Node.Node.Id));
        services.AddStartupTask<ReportsStartupTask>();
        services.AddStartupTask<ReportSchedulesStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapReportsEndpoints();

    /// <summary>Opening hours from SCH calendars.</summary>
    private sealed class SchedulingOpeningHours(ICalendarService? calendars) : IOpeningHours
    {
        public IReadOnlyList<ReportCalendar> Calendars => [.. (calendars?.GetAll() ?? []).Select(c => new ReportCalendar(c.Key, c.Name)).OrderBy(c => c.Key, StringComparer.Ordinal)];

        public IReadOnlyList<OpenPeriod>? PeriodsOf(string calendar, DateTimeOffset after, DateTimeOffset before) =>
            calendars?.Get(calendar).IsSuccess == true ? [.. calendars.GetPeriods(calendar, after, before).Select(p => new OpenPeriod(p.Start, p.End))] : null;

        public DateTimeOffset? NextEdge(string calendar, PeriodEdge edge, DateTimeOffset after)
        {
            for (var at = calendars?.NextTransition(calendar, after); at is { } time; at = calendars!.NextTransition(calendar, time))
            {
                if (calendars!.IsActive(calendar, time.AddMilliseconds(1)) == (edge == PeriodEdge.Start))
                {
                    return time;
                }
            }

            return null;
        }
    }

    /// <summary>The schedules pause while the licence restricts the site (spec LIC §10).</summary>
    private sealed class LicencePause(ILicenceGate? licence) : ISchedulePause
    {
        public bool Paused => licence?.ReportSchedulesPaused == true;
    }

    /// <summary>What the licence counts as a use of schedules (spec LIC §6).</summary>
    private sealed class Use(IReportSchedules schedules) : IOptionUsage
    {
        public string OptionKey => "opt.reports.scheduled";

        public async Task<OptionUse?> LookAsync(CancellationToken ct) => new(await schedules.AnyEnabledAsync(ct));
    }

    /// <summary>The schedules as triggers of SCH.</summary>
    private sealed class SchedulingTriggers(ITimeTriggerService triggers) : IScheduleTriggers
    {
        public const string Owner = "reports";

        public IDisposable Register(string key, ScheduleTrigger trigger, string timeZone, Func<ScheduleDue, CancellationToken, ValueTask> due) =>
            triggers.Register(Owner, key, trigger switch
            {
                CronTrigger cron => new TriggerSpec.Cron(cron.Expression, timeZone),
                CalendarTrigger calendar => new TriggerSpec.CalendarEdge(calendar.Calendar, calendar.Edge == PeriodEdge.Start ? EdgeKind.Start : EdgeKind.End),
                _ => throw new InvalidOperationException(trigger.GetType().Name),
            }, MissedPolicy.FireOnce, (fired, ct) => due(new ScheduleDue(fired.ScheduledAt, fired.FiredAt, fired.CatchUp), ct));
    }

    /// <summary>Also the schedules another node took (spec SCH §5).</summary>
    private sealed class ScheduleOwner(IServiceProvider services) : ITriggerOwner
    {
        public string Owner => SchedulingTriggers.Owner;

        public Task RegisterTriggersAsync(CancellationToken ct) => Watchpoint.Reports.ReportsModule.RegisterSchedulesAsync(services, ct);
    }

    /// <summary>Phase <c>Runtime</c>: starts to make the reports of the schedules.</summary>
    private sealed class ReportSchedulesStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Runtime;

        public string Name => "Reports: schedules";

        public Task ExecuteAsync(CancellationToken ct)
        {
            Watchpoint.Reports.ReportsModule.StartSchedules(services);
            return Task.CompletedTask;
        }
    }

    /// <summary>Phase <c>Configuration</c>: registers the object type, loads the templates after the migrations.</summary>
    private sealed class ReportsStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Reports: register the object type and load the templates";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Reports.ReportsModule.LoadAsync(services, ct);
    }
}
