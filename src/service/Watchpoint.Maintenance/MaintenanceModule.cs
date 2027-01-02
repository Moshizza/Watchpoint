using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Events.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Time;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Maintenance.Internal;
using Watchpoint.Maintenance.Internal.Storage;
using Watchpoint.Model.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Maintenance;

/// <summary>Registration of the maintenance module (spec MNT).</summary>
public static class MaintenanceModule
{
    /// <summary>
    /// Registers storage, the in-memory status, the session admission hook, the rights scope filter, the service and its
    /// background timer. Needs identity, rights, registry, events, audit and storage.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointMaintenance(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddModuleStorage<MaintenanceDbContext>(MaintenanceDbContext.ModuleName, providers => providers.Add<MaintenancePostgresDbContext>("postgres"));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSystemEvents(
            SystemEventDefinition.Create("maintenance.started", Severity.Warning, ["startedBy"],
                ("scope", "string"), ("reason", "string"), ("startedBy", "string"), ("expectedEnd", "string")),
            SystemEventDefinition.Create("maintenance.ended", Severity.Normal, [], ("id", "string"), ("endReason", "string")),
            SystemEventDefinition.Create("maintenance.overdue", Severity.Warning, [], ("id", "string"), ("expectedEnd", "string")),
            SystemEventDefinition.Create("maintenance.reminder", Severity.Normal, [], ("id", "string"), ("minutesLeft", "integer")));
        services.TryAddSingleton<MaintenanceStatus>();
        services.TryAddSingleton<IMaintenanceStatus>(sp => sp.GetRequiredService<MaintenanceStatus>());
        services.TryAddSingleton<ImpactCalculator>();
        services.TryAddSingleton<MaintenanceService>();
        services.TryAddSingleton<IMaintenanceService>(sp => sp.GetRequiredService<MaintenanceService>());
        services.AddSingleton<Watchpoint.Audit.Contracts.IAuditQueueStatistics>(sp => sp.GetRequiredService<MaintenanceService>());
        services.AddSingleton<ISessionAdmission, MaintenanceAdmission>();
        services.AddSingleton<IVisibleScopePostFilter, MaintenanceScopeFilter>();
        services.TryAddSingleton<MaintenanceMetrics>();
        services.AddConfigurationPart(ConfigurationParts.Maintenance, (sp, ct) => sp.GetRequiredService<MaintenanceService>().ReloadAsync(ct));
        services.TryAddSingleton<ILeaseGate, AlwaysHeldLeaseGate>();
        services.AddHostedService<MaintenanceTimerService>();
        return services;
    }

    /// <summary>
    /// Restores active periods from storage; the host calls it after the schema migrations.
    /// </summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        _ = services.GetService<MaintenanceMetrics>();
        await services.GetRequiredService<MaintenanceService>().RestoreAsync(cancellationToken).ConfigureAwait(false);
    }
}
