using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Events.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Maintenance.Internal;
using Watchpoint.Maintenance.Internal.Storage;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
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
        services.TryAddSingleton<MaintenanceStatus>();
        services.TryAddSingleton<IMaintenanceStatus>(sp => sp.GetRequiredService<MaintenanceStatus>());
        services.TryAddSingleton<ImpactCalculator>();
        services.TryAddSingleton<MaintenanceService>();
        services.TryAddSingleton<IMaintenanceService>(sp => sp.GetRequiredService<MaintenanceService>());
        services.AddSingleton<ISessionAdmission, MaintenanceAdmission>();
        services.AddSingleton<IVisibleScopePostFilter, MaintenanceScopeFilter>();
        services.TryAddSingleton<MaintenanceMetrics>();
        services.AddHostedService<MaintenanceTimerService>();
        return services;
    }

    /// <summary>
    /// Registers the module's system events into the catalogue and restores active periods from storage; the host calls
    /// it after the schema migrations.
    /// </summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<ISystemEventCatalogue>() is { } catalogue)
        {
            Register(catalogue);
        }

        _ = services.GetService<MaintenanceMetrics>();
        await services.GetRequiredService<MaintenanceService>().RestoreAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Register(ISystemEventCatalogue catalogue)
    {
        Add(catalogue, "maintenance.started", Severity.Warning, "maintenance.started.title", ["startedBy"],
            ("scope", "string"), ("reason", "string"), ("startedBy", "string"), ("expectedEnd", "string"));
        Add(catalogue, "maintenance.ended", Severity.Normal, "maintenance.ended.title", [],
            ("id", "string"), ("endReason", "string"));
        Add(catalogue, "maintenance.overdue", Severity.Warning, "maintenance.overdue.title", [],
            ("id", "string"), ("expectedEnd", "string"));
        Add(catalogue, "maintenance.reminder", Severity.Normal, "maintenance.reminder.title", [],
            ("id", "string"), ("minutesLeft", "integer"));
    }

    private static void Add(ISystemEventCatalogue catalogue, string kind, Severity severity, string titleKey, string[] personal, params (string Name, string Type)[] fields)
    {
        var properties = fields.ToDictionary(f => f.Name, f => new { type = f.Type });
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties });
        catalogue.Register(new SystemEventDefinition(kind, severity, new ParameterSchema(schema), titleKey, personal, DeviceBound: false));
    }
}
