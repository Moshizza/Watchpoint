using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Time;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.Enforcement;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Internal.Portal;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Licensing;

/// <summary>Registration of the licensing module (spec LIC).</summary>
public static class LicensingModule
{
    /// <summary>
    /// Registers storage, footprint collection (OS-specific), usage calculation, validation and the
    /// <see cref="ILicenceGate"/>. Needs Registry, Identity and Model (spec LIC §2).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets <see cref="LicensingOptions.DataDirectory"/> (e.g. from the node's <c>Paths:Data</c>,
    /// the convention other modules use); when omitted, the clock guard and installation id files are written under the
    /// current directory.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointLicensing(this IServiceCollection services, Action<LicensingOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new LicensingOptions();
        configure?.Invoke(options);
        services.AddModuleStorage<LicensingDbContext>(LicensingDbContext.ModuleName, providers => providers.Add<LicensingPostgresDbContext>("postgres"));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(options);

        if (OperatingSystem.IsWindows())
        {
            services.TryAddSingleton<IWindowsHardwareInfo, WmiWindowsHardwareInfo>();
            services.TryAddSingleton<IFootprintCollector, WindowsFootprintCollector>();
            services.TryAddSingleton<IChip, WindowsChip>();
        }
        else
        {
            services.TryAddSingleton<IFootprintCollector>(_ => new LinuxFootprintCollector());
            services.TryAddSingleton<IChip>(_ => new LinuxChip());
        }

        services.TryAddSingleton<ChipKeys>();

        services.TryAddSingleton<RecordKeys>();
        services.TryAddSingleton(sp => ActivatorUtilities.CreateInstance<LicenceRecords>(sp, TrustedKeys.Embedded));
        services.TryAddSingleton(sp => new InstallationIdProvider(
            sp.GetRequiredService<LicensingOptions>().SiteId, sp.GetRequiredService<LicensingOptions>().InstallationIdFilePath));
        services.TryAddSingleton<IReleaseDateProvider, TodayReleaseDateProvider>();
        services.TryAddSingleton<IDeviceLicenceClassResolver, TypeCatalogLicenceClassResolver>();
        services.TryAddSingleton<IMobileUserSightings, EfMobileUserSightings>();
        services.TryAddSingleton<IRemoteHostsSource, NotYetAvailableRemoteHostsSource>();
        services.TryAddSingleton<IFeatureUsageSource, NotYetAvailableFeatureUsageSource>();
        services.TryAddSingleton<UsageCalculator>();
        services.TryAddSingleton<SecondCount>();
        services.TryAddSingleton<ClientAddresses>();
        services.TryAddSingleton(sp => new FirstVersion(() => sp.GetService<IVersionService>()));
        services.TryAddSingleton(sp => ActivatorUtilities.CreateInstance<LicenceValidator>(sp, sp.GetRequiredService<LicensingOptions>()));
        services.TryAddSingleton<Watchpoint.Cluster.Contracts.INodeStanding>(sp => new NodeStanding(sp.GetRequiredService<LicenceValidator>()));
        services.TryAddSingleton<ILicenceGate>(sp => new LicenceGate(sp.GetRequiredService<LicenceValidator>(), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<ValidationScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<ValidationScheduler>());
        services.AddSingleton(sp => new LicenceImporter(
            sp.GetRequiredService<IDbContextFactory<LicensingDbContext>>(), sp.GetRequiredService<LicenceValidator>(), sp.GetRequiredService<LicenceRecords>(),
            TrustedKeys.Embedded, sp.GetRequiredService<IAuditSink>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<LicenceImporter>>()));
        services.AddHostedService<LicenceWatch>();
        services.AddHostedService<ClockWatch>();
        services.TryAddSingleton(sp => new InstallationKey(
            sp.GetRequiredService<IDbContextFactory<LicensingDbContext>>(), sp.GetRequiredService<ISecretVault>(),
            sp.GetRequiredService<IAuditSink>()));
        services.TryAddSingleton<IPushRelaySignature, PushRelaySigner>();
        services.TryAddSingleton<NodeFootprints>();
        services.TryAddSingleton<LicenceRequests>();
        services.TryAddSingleton<DraftForecast>();

        // The portal (spec LIC §8, §9): nothing is called unless an address is configured.
        services.TryAddSingleton(sp => new PortalClient(PortalClient.Address(sp.GetRequiredService<LicensingOptions>().PortalUrl),
            PortalClient.CreateHandler(sp.GetRequiredService<LicensingOptions>().PortalKeyPin)));
        services.TryAddSingleton(sp => ActivatorUtilities.CreateInstance<OnlineRequests>(sp));
        services.TryAddSingleton(sp => ActivatorUtilities.CreateInstance<CheckInService>(sp, TrustedKeys.Embedded));
        services.AddHostedService<PortalWorker>();

        // The gates (spec LIC §10).
        services.TryAddSingleton<LicenceGuard>();
        services.AddSingleton<IHistoryWindow>(sp => new HistoryWindowGuard(sp.GetRequiredService<LicenceGuard>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ISessionAdmission>(sp => new SeatGuard(sp.GetRequiredService<LicenceGuard>(), sp.GetRequiredService<ISessionRegistry>,
            sp.GetRequiredService<UsageCalculator>, sp.GetService<ILogger<SeatGuard>>()));
        services.AddSingleton<ILicenceProjection>(sp => new PublishGuard(sp.GetRequiredService<LicenceGuard>(), sp.GetRequiredService<UsageCalculator>(),
            sp.GetRequiredService<IDeviceLicenceClassResolver>(), () => sp.GetService<IVersionService>(), sp.GetRequiredService<SecondCount>()));
        services.Replace(ServiceDescriptor.Singleton<IConnectionAdmission>(sp => new ConnectionGuard(
            sp.GetRequiredService<LicenceGuard>(), () => FeaturesInUse(sp))));
        services.AddHostedService<LicenceBanner>();
        services.TryAddSingleton<WarningSettingsStore>();
        services.TryAddSingleton<LicenceWarnings>();
        services.TryAddSingleton<ILicenceWarningsDue>(sp => sp.GetRequiredService<LicenceWarnings>());
        services.AddHostedService<LicenceNotifier>();
        services.TryAddSingleton<ILicenceStepUp>(sp => new OnceStepUp(
            (token, session) => sp.GetRequiredService<IAuthenticationService>().ValidateStepUp(token, session), sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    // Resolved when asked: the connection manager itself asks the admission.
    private static HashSet<string> FeaturesInUse(IServiceProvider services)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (services.GetService<IConnectionManager>() is not { } connections || services.GetService<IPackageCatalog>() is not { } packages)
        {
            return used;
        }

        foreach (var connection in connections.List())
        {
            if (packages.Get(connection.PackageId, connection.PackageVersion).TryGetValue(out var package, out _)
                && ConnectionGuard.Feature(package) is { } feature)
            {
                used.Add(feature);
            }
        }

        return used;
    }

    /// <summary>
    /// Runs the first validation (spec LIC §7: at start, phase <c>Edge</c>, before <c>Connections</c>); the host
    /// calls it after the schema migrations.
    /// </summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        await services.GetRequiredService<ValidationScheduler>().RunAtStartAsync(cancellationToken).ConfigureAwait(false);
    }
}
