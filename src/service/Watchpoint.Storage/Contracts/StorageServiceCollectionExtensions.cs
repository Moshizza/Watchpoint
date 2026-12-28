using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Storage.Internal;

namespace Watchpoint.Storage.Contracts;

/// <summary>Registration of the storage module (providers register themselves, e.g. <c>AddPostgresStorage()</c>).</summary>
public static class StorageServiceCollectionExtensions
{
    /// <summary>Health check name (tag <c>ready</c>).</summary>
    public const string HealthCheckName = "storage";

    /// <summary>Registers settings, store map, connections, state store, start-up (wait and migrations), health check and metrics.</summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">The configuration root (section <c>Database</c>).</param>
    /// <param name="isDevelopment">Whether the node runs in Development (<c>PasswordDev</c> allowed).</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddWatchpointStorage(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(StorageSettings.Bind(configuration));
        services.AddSingleton(new StorageEnvironment(isDevelopment));
        services.AddSingleton<StoreMapHolder>();
        services.AddSingleton<IStoreConnectionFactory, StoreConnectionFactory>();
        services.TryAddSingleton<IDatabasePasswordProvider, DevelopmentPasswordProvider>();
        services.AddSingleton<ModuleContextActivator>();
        services.AddSingleton<IModuleMigrator, EfModuleMigrator>();
        services.TryAddSingleton(new StorageProgram(Guid.Empty, Environment.MachineName, typeof(StorageServiceCollectionExtensions).Assembly.GetName().Version ?? new Version(1, 0, 0, 0)));
        services.AddSingleton<DatabaseGate>();
        services.AddSingleton<MigrationRunner>();
        services.AddHostedService<RunningVersion>();
        services.AddSingleton<IStorageStartup, StorageStartup>();
        services.AddMetrics();
        services.AddSingleton<StorageMetrics>();
        services.AddSingleton<IStateStore>(sp =>
        {
            var connections = sp.GetRequiredService<IStoreConnectionFactory>();
            var inner = connections.GetProvider(StoreKind.State).CreateStateStore(connections.GetDatabase(StoreKind.State));
            return ActivatorUtilities.CreateInstance<InstrumentedStateStore>(sp, inner);
        });
        services.AddSingleton<IEventLogIdentityStore>(sp =>
        {
            var connections = sp.GetRequiredService<IStoreConnectionFactory>();
            return (IEventLogIdentityStore)connections.GetProvider(StoreKind.State).CreateStateStore(connections.GetDatabase(StoreKind.State));
        });
        services.AddHostedService<DatabaseSizePoller>();
        services.AddSingleton<ConfigurationRevisions>();
        services.AddSingleton<IConfigurationRevisions>(sp => sp.GetRequiredService<ConfigurationRevisions>());
        services.AddHostedService(sp => sp.GetRequiredService<ConfigurationRevisions>());
        services.AddSingleton<IConfigurationWriter, ConfigurationWriter>();
        services.AddHealthChecks().AddCheck<StorageHealthCheck>(HealthCheckName, tags: ["ready"]);
        return services;
    }
}
