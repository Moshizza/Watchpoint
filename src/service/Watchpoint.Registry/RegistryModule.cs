using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Watchpoint.Registry.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Registry;

/// <summary>
/// Service collection extensions for registering Watchpoint Registry module.
/// </summary>
public static class RegistryModule
{
    /// <summary>The health check name registered under the <c>ready</c> tag (REG §12).</summary>
    public const string RegistrySiteHealthCheckName = "registry-site";

    /// <summary>
    /// Adds Watchpoint Registry services, including DbContext, in-memory reader, writer and the transactional outbox
    /// (<see cref="IRegistryOutbox"/>, published to the event log by the pipeline module).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="siteId">
    /// The installation's site id (<c>Site:Id</c> of the node settings, HST §4). The site row is created with this id
    /// (REG §4 R1); a stored row with another id is kept and reported once (event 1504).
    /// </param>
    public static IServiceCollection AddWatchpointRegistry(this IServiceCollection services, SiteId siteId)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddModuleStorage<RegistryDbContext>(
            RegistryDbContext.ModuleName,
            providers => providers.Add<RegistryPostgresDbContext>("postgres"));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<RegistryOutbox>();
        services.TryAddSingleton<IRegistryOutbox>(sp => sp.GetRequiredService<RegistryOutbox>());
        services.TryAddSingleton<DeviceEnrichmentCache>();
        services.TryAddSingleton<RegistryChangeFeed>();
        services.TryAddSingleton(sp => new RegistrySiteHealthCheck(
            sp.GetRequiredService<IRegistryReader>(), siteId, sp.GetRequiredService<RegistrySnapshotStore>()));
        services.AddHealthChecks().AddCheck<RegistrySiteHealthCheck>(RegistrySiteHealthCheckName, tags: ["ready"]);

        // Loaded by LoadAsync (start-up) or by the first write.
        services.AddSingleton(sp => new RegistrySnapshotStore(
            sp.GetRequiredService<IDbContextFactory<RegistryDbContext>>(), siteId, sp.GetService<ILogger<RegistrySnapshotStore>>()));
        services.AddSingleton<Func<RegistrySnapshot>>(sp =>
        {
            var store = sp.GetRequiredService<RegistrySnapshotStore>();
            return () => store.Current;
        });
        services.AddSingleton<Action<RegistrySnapshot>>(sp => sp.GetRequiredService<RegistrySnapshotStore>().Replace);

        services.TryAddSingleton<IRegistryReader, RegistryReader>();
        services.TryAddSingleton<RegistryWriter>();
        services.TryAddSingleton<IRegistryWriter>(sp => sp.GetRequiredService<RegistryWriter>());
        services.TryAddSingleton<RegistryFollower>();
        services.TryAddSingleton<IRegistryCatchUp>(sp => sp.GetRequiredService<RegistryFollower>());
        services.AddSingleton<Watchpoint.Storage.Contracts.ISelfRevisionedPart>(sp => sp.GetRequiredService<RegistryFollower>());
        services.AddHostedService(sp => sp.GetRequiredService<RegistryFollower>());
        services.TryAddSingleton(sp => sp.GetRequiredService<IRegistryWriter>() as IRegistryTransactionalWriter
            ?? throw new InvalidOperationException("The registry writer does not write in a caller's transaction."));
        services.TryAddSingleton<IInventoryReconciler, InventoryReconciler>();
        services.TryAddSingleton<IDiscoveredDevices, DiscoveredDevices>();
        services.TryAddSingleton<IRegistryDeviceCounts, RegistryDeviceCounts>();

        return services;
    }

    /// <summary>
    /// Loads the registry into memory (REG §7.1); the host calls it after the schema migrations and before anything reads
    /// the registry. Reading it earlier throws <see cref="InvalidOperationException"/>.
    /// </summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<RegistrySnapshotStore>().LoadAsync(cancellationToken);
    }
}
