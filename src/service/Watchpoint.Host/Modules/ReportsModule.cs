using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Ids;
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
        services.AddWatchpointReports(NodeId.From(context.Node.Node.Id));
        services.AddStartupTask<ReportsStartupTask>();
        services.AddStartupTask<ReportSchedulesStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapReportsEndpoints();

    /// <summary>Opening hours from SCH calendars.</summary>
    private sealed class SchedulingOpeningHours(ICalendarService? calendars) : IOpeningHours
    {
        public IReadOnlyList<OpenPeriod>? PeriodsOf(string calendar, DateTimeOffset after, DateTimeOffset before) =>
            calendars?.Get(calendar).IsSuccess == true ? [.. calendars.GetPeriods(calendar, after, before).Select(p => new OpenPeriod(p.Start, p.End))] : null;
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
