using Watchpoint.Events.Contracts;
using Watchpoint.Hosting;

namespace Watchpoint.Host.Modules;

/// <summary>Licensing module (spec LIC, HST §5.2): footprints, licence verification, usage and quotas.</summary>
public sealed class LicensingModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Licensing";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        Watchpoint.Licensing.LicensingModule.AddWatchpointLicensing(services, options =>
        {
            options.DataDirectory = context.Paths.Data;
            options.SiteId = context.Node.Site.Id;
            options.NodeId = context.Node.Node.Id.ToString();
            options.PortalUrl = context.Configuration["Licensing:PortalUrl"] ?? string.Empty;
            options.PortalKeyPin = context.Configuration["Licensing:PortalKeyPin"] ?? string.Empty;
        });
        services.AddSingleton<Watchpoint.Licensing.Contracts.ILicenceNotices, LicenceNotices>();
        services.AddSingleton<Watchpoint.Licensing.Contracts.ILicenceWarningPort, LicenceWarningPort>();
        services.AddSingleton<Watchpoint.Notifications.Contracts.INotificationStillDue, LicenceWarningsStillDue>();
        services.AddSingleton<Watchpoint.Notifications.Contracts.Push.IPushRelaySigner, PushRelaySigner>();
        services.AddSystemEvents(LicenceClockEvents.Definition);
        services.AddSingleton<Watchpoint.Licensing.Contracts.ILicenceClockEvents>(sp => new LicenceClockEvents(sp.GetRequiredService<ISystemEventPublisher>(), context.Node.Node.Name));
        services.AddStartupTask<LicensingStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => Watchpoint.Licensing.LicensingEndpoints.MapLicensingEndpoints(endpoints);

    /// <summary>Phase <c>Edge</c>: runs the first validation, before the host starts integration connections (phase <c>Connections</c>).</summary>
    private sealed class LicensingStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Edge;

        public string Name => "Licensing: initial validation";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Licensing.LicensingModule.LoadAsync(services, ct);
    }
}
