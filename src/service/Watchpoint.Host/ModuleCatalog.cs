using Watchpoint.Host.Modules;
using Watchpoint.Hosting;

namespace Watchpoint.Host;

/// <summary>
/// Static catalogue of compiled modules in the product (spec HST §5.2).
/// </summary>
public static class ModuleCatalog
{
    /// <summary>
    /// Static, ordered list of modules compiled into the host.
    /// In M1 / T1.01, other modules are stubbed or added in their respective tasks.
    /// </summary>
    public static readonly IWatchpointModule[] All =
    [
        new SecretsModule(),
        new StorageModule(),
        new FilesModule(),
        new ModelModule(),
        new RegistryModule(),
        new PipelineModule(),
        new ClusterModule(),
        new StateModule(),
        new HistoryModule(),
        new AuditModule(),
        new EventsModule(),
        new SchedulingModule(),
        new AlarmsModule(),
        new IdentityModule(),
        new IntegrationRuntimeModule(),
        new CommandsModule(),
        new RightsModule(),
        new ConfigurationModule(),
        new SynopticsModule(),
        new VideoModule(),
        new MaintenanceModule(),
        new AutomationsModule(),
        new ScriptingModule(),
        new LicensingModule(),
        new FederationModule(),
        new NotificationsModule(),
        new ReportsModule(),
        new HealthModule(),
        new ApiModule(),

        // Other modules are added by their tasks, in this order (HST §5.2):
        // new KernelModule(), [SecretsModule], [StorageModule], [ModelModule],
        // [RegistryModule], [PipelineModule], [StateModule], [HistoryModule], [AuditModule], [IdentityModule],
        // [IntegrationRuntimeModule], [CommandsModule], [ApiModule],
    ];
}
