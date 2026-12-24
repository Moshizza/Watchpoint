using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Configuration;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Providers;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Storage;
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
        services.TryAddSingleton<DataSourceCatalogue>();
        services.TryAddSingleton<TemplateValidator>();
        services.TryAddSingleton(sp => new ReportTexts(sp.GetService<ITypeResources>()));
        services.TryAddSingleton<ReportExecutor>();
        services.TryAddSingleton<HtmlRenderer>();
        services.TryAddSingleton<TemplateStore>();
        services.TryAddSingleton<ReportService>();
        services.TryAddSingleton<ReportAudit>();
        services.TryAddSingleton<CsvRenderer>();
        services.TryAddSingleton<XlsxRenderer>();
        services.TryAddSingleton<ReportQueue>();
        services.TryAddSingleton<RunStore>();
        services.TryAddSingleton(new ReportsNode(node.Value));
        services.TryAddSingleton<RunService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFileAccessPolicy, OutputPolicy>());
        services.TryAddSingleton<ReportTemplateObjectType>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigApplier, ReportConfigApplier>());
        return services;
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
            new HashSet<string>(["text/html", "text/csv", "application/zip", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"], StringComparer.Ordinal),
            RunService.Retention, Sensitive: true));
        await services.GetRequiredService<TemplateStore>().LoadAsync(cancellationToken).ConfigureAwait(false);
        await services.GetRequiredService<RunStore>().CleanAsync(services.GetRequiredService<ReportsNode>().Id, services.GetRequiredService<TimeProvider>().GetUtcNow(), RunService.Retention, cancellationToken)
            .ConfigureAwait(false);
    }
}
