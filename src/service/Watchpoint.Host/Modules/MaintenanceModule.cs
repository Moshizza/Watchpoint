using Watchpoint.Hosting;

namespace Watchpoint.Host.Modules;

/// <summary>Maintenance module (spec MNT, HST §5.2): site/location maintenance periods, session gate, auto-end, reminders.</summary>
public sealed class MaintenanceModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Maintenance";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        Watchpoint.Maintenance.MaintenanceModule.AddWatchpointMaintenance(services);
        services.AddStartupTask<MaintenanceStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => Watchpoint.Maintenance.MaintenanceEndpoints.MapMaintenanceEndpoints(endpoints);

    /// <summary>Phase <c>Configuration</c>: registers system events and restores active periods once the schema migrations have run.</summary>
    private sealed class MaintenanceStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Maintenance: register events and restore active periods";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Maintenance.MaintenanceModule.LoadAsync(services, ct);
    }
}
