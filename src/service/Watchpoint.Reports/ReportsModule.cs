using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Model.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal;
using Watchpoint.Reports.Internal.Bi;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Configuration;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Export;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Pdf;
using Watchpoint.Reports.Internal.Providers;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Schedules;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Reports;

/// <summary>Registration of the reports module (spec RPT).</summary>
public static class ReportsModule
{
    /// <summary>Registers the templates, the data sources, the execution and the rendering. Needs alarms, events, registry, identity and storage.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="node">This node.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointReports(this IServiceCollection services, NodeId node)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddModuleStorage<ReportsDbContext>(ReportsDbContext.ModuleName, providers => providers.Add<ReportsPostgresDbContext>("postgres"));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<LocationNames>();
        services.TryAddSingleton<IReportNames>(sp => sp.GetRequiredService<LocationNames>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, AlarmStatsSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, AlarmListSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, EventCountsSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, EventListSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, NotesSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, AccessSummarySource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, AccessDenialsSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, AvailabilitySource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, IntrusionListSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, IntrusionArmingSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, OperatorsSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, CommandListSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, CommandStatsSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, AuditSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, MaintenanceSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDataSource, PropertySeriesSource>());
        services.TryAddSingleton<DataSourceCatalogue>();
        services.TryAddSingleton<TemplateValidator>();
        services.TryAddSingleton(sp => new ReportTexts(sp.GetService<ITypeResources>()));
        services.TryAddSingleton<ReportExecutor>();
        services.TryAddSingleton<HtmlRenderer>();
        services.TryAddSingleton<TemplateStore>();
        services.AddConfigurationPart(ConfigurationParts.Reports, (sp, ct) => sp.GetRequiredService<TemplateStore>().LoadAsync(ct));
        services.TryAddSingleton<ReportService>();
        services.TryAddSingleton<ReportAudit>();
        services.TryAddSingleton<CsvRenderer>();
        services.TryAddSingleton<XlsxRenderer>();
        services.AddOptions<PdfOptions>().BindConfiguration(PdfOptions.Section);
        services.TryAddSingleton<PdfBrowser>();
        services.AddHostedService<PdfCheck>();
        services.TryAddSingleton<BiDatabases>();
        services.TryAddSingleton<BiAccessService>();
        services.AddHostedService<BiViews>();
        services.TryAddSingleton<ReportQueue>();
        services.TryAddSingleton<RunStore>();
        services.TryAddSingleton(new ReportsNode(node.Value));
        services.TryAddSingleton<RunService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFileAccessPolicy, OutputPolicy>());
        services.TryAddSingleton<ILeaseGate, AlwaysHeldLeaseGate>();
        services.TryAddSingleton<ScheduleStore>();
        services.TryAddSingleton<IReportSchedules>(sp => sp.GetRequiredService<ScheduleStore>());
        services.TryAddSingleton<ScheduleTimes>();
        services.TryAddSingleton<ScheduleSignal>();
        services.TryAddSingleton<ScheduleService>();
        services.TryAddSingleton<ScheduleTriggers>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICalendarReferenceProvider, ScheduleCalendars>());
        services.TryAddSingleton<ScheduleRecipients>();
        services.TryAddSingleton<ReportPeople>();
        services.TryAddSingleton<ReportDelivery>();
        services.TryAddSingleton<ScheduleWorker>();
        services.AddOptions<ExportOptions>().BindConfiguration(ExportOptions.Section);
        services.TryAddSingleton<ExportFolders>();
        services.TryAddSingleton<ExportWorker>();
        services.TryAddSingleton<ExportCheck>();
        services.AddHostedService(sp => sp.GetRequiredService<ExportCheck>());
        services.TryAddSingleton<ReportTemplateObjectType>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigApplier, ReportConfigApplier>());
        return services;
    }

    /// <summary>Why PDF does not work on this node although its browser is there, for the health of the system.</summary>
    /// <param name="services">The node service provider.</param>
    /// <returns><c>sandbox</c> or <c>not_started</c>; <see langword="null"/> when it works or is not installed.</returns>
    public static string? PdfProblem(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<PdfBrowser>().Unavailable is { } reason and not PdfBrowser.NotInstalled ? reason : null;
    }

    /// <summary>Whether PDF is installed on this node.</summary>
    /// <param name="services">The node service provider.</param>
    /// <returns><see langword="true"/> when its browser is there.</returns>
    public static bool PdfInstalled(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<PdfBrowser>().Unavailable != PdfBrowser.NotInstalled;
    }

    /// <summary>The export folders of this node and those its schedules name, for the health of the system.</summary>
    /// <param name="services">The node service provider.</param>
    /// <returns>Their names, each with the error code of what is wrong; <see langword="null"/> when nothing is.</returns>
    public static IReadOnlyList<(string Name, string? Problem)> ExportFolders(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<ExportFolders>().Problems;
    }

    /// <summary>Starts to make the reports of the schedules; the host calls it when the node is ready.</summary>
    /// <param name="services">The node service provider.</param>
    public static void StartSchedules(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<ScheduleWorker>().Start();
        services.GetRequiredService<ExportWorker>().Start();
        services.GetRequiredService<ExportCheck>().Start();
    }

    /// <summary>Registers the schedules with <see cref="IScheduleTriggers"/>; the host calls it whenever SCH asks for the triggers.</summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    public static Task RegisterSchedulesAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<ScheduleTriggers>().RegisterAsync(cancellationToken);
    }

    /// <summary>Registers the object type and loads the templates; the host calls it after the schema migrations.</summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetService<IConfigObjectTypeRegistry>()?.Register(services.GetRequiredService<ReportTemplateObjectType>());
        services.GetRequiredService<IFileCategories>().Register(new FileCategory(RunService.FileCategory, ReportsDbContext.ModuleName, 200L * 1024 * 1024,
            new HashSet<string>(["text/html", "application/pdf", "text/csv", "application/zip", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"], StringComparer.Ordinal),
            RunService.Retention, Sensitive: true));
        await services.GetRequiredService<TemplateStore>().LoadAsync(cancellationToken).ConfigureAwait(false);
        await services.GetRequiredService<RunStore>().CleanAsync(services.GetRequiredService<ReportsNode>().Id, services.GetRequiredService<TimeProvider>().GetUtcNow(), RunService.Retention, cancellationToken)
            .ConfigureAwait(false);
    }
}
