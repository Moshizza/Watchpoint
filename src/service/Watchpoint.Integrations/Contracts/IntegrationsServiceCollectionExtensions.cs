using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Api.Contracts.Live;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Internal;
using Watchpoint.Integrations.Internal.Connections;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Internal.Packages;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading;
using Watchpoint.Model.Documents;
using Watchpoint.Model.Documents.Library;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Integrations.Contracts;

/// <summary>Service registration of the integration runtime (spec IRT §3). Requires the Model and Storage modules.</summary>
public static class IntegrationsServiceCollectionExtensions
{
    /// <summary>Adds the package catalogue, watcher, verifier, load contexts and the <c>wp_integrations</c> storage.</summary>
    /// <param name="services">The services.</param>
    /// <param name="options">The settings.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddWatchpointIntegrations(this IServiceCollection services, IntegrationsOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IDocumentReader>(_ => DocumentReaderFactory.FromEmbeddedSchemas());
        services.TryAddSingleton<ILibraryValidator, LibraryValidator>();
        services.AddSingleton(options);
        services.AddSingleton<TrustedKeys>(sp => ActivatorUtilities.CreateInstance<TrustedKeys>(sp));
        services.AddSingleton<SignatureVerifier>();
        services.AddSingleton<PackageVerifier>();
        services.AddSingleton<PackageLoadContextPool>();
        services.TryAddSingleton<IPackageConnections, NoPackageConnections>();
        services.TryAddSingleton<IPackageStore, EfPackageStore>();
        services.TryAddSingleton<IFolderChangeSourceFactory, FileSystemFolderChangeSource.Factory>();
        services.AddSingleton<IntegrationAudit>();
        services.AddSingleton<Audit.Contracts.IAuditQueueStatistics>(sp => sp.GetRequiredService<IntegrationAudit>());
        services.AddSingleton<PackageCatalog>(sp => ActivatorUtilities.CreateInstance<PackageCatalog>(sp));
        services.AddSingleton<IPackageCatalog>(sp => sp.GetRequiredService<PackageCatalog>());
        services.AddSingleton<ISelfRevisionedPart>(sp => new PackagesPart(sp.GetRequiredService<PackageCatalog>()));
        services.AddSingleton<PackageWatcher>();
        services.AddSingleton<IPackageWatcher>(sp => sp.GetRequiredService<PackageWatcher>());
        services.AddSingleton<IntegrationsMetrics>();

        services.AddModuleStorage<IntegrationsDbContext>(IntegrationsDbContext.ModuleName, p => p.Add<IntegrationsPostgresDbContext>("postgres"));
        services.AddHealthChecks().AddCheck<PackageScanHealthCheck>(PackageScanHealthCheck.Name, tags: ["ready"]);
        return services;
    }

    /// <summary>
    /// Adds the connections (spec IRT §7–§10, T1.16): the connection manager (also <see cref="IConnectionCommandChannel"/>
    /// and the ingest's <c>IIngestFloodingListener</c>), the in-process host and the connector context. Needs the
    /// services of PIP (ingest), REG (reader, writer, reconciler), SEC (vault) and MOD.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="options">The <c>Connections:*</c> settings.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddWatchpointConnections(this IServiceCollection services, ConnectionsOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddSingleton(options);
        services.AddSingleton<InboundRouter>();
        services.AddSingleton(sp => new UdpDispatcher(sp.GetRequiredService<ILoggerFactory>().CreateLogger<UdpDispatcher>()));
        services.AddSingleton(sp => new ConnectorMeter(sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));
        services.TryAddSingleton<IConnectionRepository, EfConnectionRepository>();
        services.TryAddSingleton<Registry.Contracts.IRegistryConnectionCheck, StoredConnectionCheck>();
        services.TryAddSingleton<IConnectionStoreRepository, EfConnectionStoreRepository>();
        services.TryAddSingleton<IConnectionAdmission, AllowAllConnectionAdmission>();
        services.AddSingleton<InProcessHost>();
        services.AddSingleton<IConnectionHost>(sp =>
        {
            List<IConnectionHost> hosts = [sp.GetRequiredService<InProcessHost>()];
            if (sp.GetService<Hosting.Contracts.IIsolatedHosts>() is { } isolated)
            {
                hosts.Add(new IsolatedHost(sp.GetRequiredService<PackageCatalog>(), isolated));
            }

            if (sp.GetService<Hosting.Contracts.IRemoteHosts>() is { } remote && sp.GetService<HostRegistry>() is { } registry)
            {
                hosts.Add(new RemoteConnectionHost(sp.GetRequiredService<PackageCatalog>(), remote, registry,
                    sp.GetService<Hosting.Contracts.HostingOptions>() ?? new Hosting.Contracts.HostingOptions(), sp.GetService<TimeProvider>() ?? TimeProvider.System,
                    sp.GetRequiredService<ILogger<RemoteConnectionHost>>()));
            }

            return new ConnectionHostRouter(hosts);
        });
        services.AddSingleton<ConnectorContextFactory>();
        services.AddSingleton<InventoryCoordinator>();
        services.AddSingleton(sp => new ConnectionStateRecorder(sp.GetRequiredService<IConnectionRepository>(), sp.GetRequiredService<IObservationIngest>(),
            sp.GetRequiredService<Registry.Contracts.IRegistryReader>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ConnectionStateRecorder>>(), sp.GetService<IEventLogWriter>(), sp.GetService<ILogRecordTypeRegistry>()));
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ConnectionManager>(sp));
        services.AddSingleton<IConnectionManager>(sp => sp.GetRequiredService<ConnectionManager>());
        services.AddSingleton<IConnectionUpgrades>(sp => sp.GetRequiredService<ConnectionManager>());
        services.AddSingleton<IUpgradeBatches>(sp => sp.GetRequiredService<ConnectionManager>());
        services.AddSingleton<IConnectionTransactionalWriter>(sp => sp.GetRequiredService<ConnectionManager>());
        services.AddSingleton<Live.IConnectionStatusFeed, Live.ConnectionManagerStatusFeed>();
        services.AddLiveTopic<Live.ConnectionsTopic>();
        services.AddSingleton<IConnectionCommandChannel>(sp => sp.GetRequiredService<ConnectionManager>());
        // The pictures are the video module's, which depends on this channel.
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<NodeVideoChannel>(sp, new Func<IVideoPictures?>(sp.GetService<IVideoPictures>)));
        services.AddSingleton<IConnectionVideoChannel>(sp => sp.GetRequiredService<NodeVideoChannel>());
        services.AddSingleton<IPtzChannel>(sp => sp.GetRequiredService<NodeVideoChannel>());
        services.AddHostedService(sp => sp.GetRequiredService<NodeVideoChannel>());
        services.AddSingleton<IConnectionsLifecycle>(sp => sp.GetRequiredService<ConnectionManager>());

        // Resolved on first use: the manager depends on the catalogue and the ingest, which depend on these.
        services.Replace(ServiceDescriptor.Singleton<IPackageConnections, LazyPackageConnections>());
        services.AddSingleton<IIngestFloodingListener, LazyFloodingListener>();
        return services;
    }

    /// <summary>
    /// Adds the host registry (IHO §7): <see cref="IHostRegistry"/>, its storage (<c>wp_integrations.hosts</c>, <c>host_events</c>), the
    /// <c>hosts</c> live topic, and its observer of the isolated hosts (<see cref="Hosting.Contracts.IIsolatedHostDirectory"/>, when
    /// isolated hosts are registered). Start it with <see cref="IHostRegistryStartup"/> before the connections.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddWatchpointHostRegistry(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<HostRegistryFeed>();
        services.AddSingleton<Hosting.Contracts.IHostObserver>(sp => sp.GetRequiredService<HostRegistryFeed>());
        services.TryAddSingleton<IHostRepository, EfHostRepository>();
        services.TryAddSingleton<IPairingRepository, EfPairingRepository>();
        services.TryAddSingleton<IRemoteHostAdmission, AllowAllRemoteHostAdmission>();
        services.AddSingleton(sp => new HostRegistry(sp.GetRequiredService<HostRegistryFeed>(), sp.GetRequiredService<IHostRepository>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<ILogger<HostRegistry>>(), sp.GetService<Hosting.Contracts.IIsolatedHostDirectory>(),
            sp.GetService<Hosting.Contracts.IRemoteHosts>(), sp.GetRequiredService<IPairingRepository>(),
            () => sp.GetService<IConnectionManager>()?.List() ?? [], sp.GetService<Audit.Contracts.IAuditSink>(),
            sp.GetService<Kernel.Cluster.IWorkOwnership>(), sp.GetService<IRemoteHostAdmission>));

        // What the remote host link trusts (IHO §8, design D5): the registry's credentials and revocations, the site CA.
        services.AddSingleton<Hosting.Contracts.IRemoteHostTrust>(sp => new RemoteHostTrust(sp.GetRequiredService<HostRegistry>,
            sp.GetRequiredService<Secrets.Contracts.ISiteCertificateService>(), sp.GetRequiredService<TrustedKeys>(),
            sp.GetService<Hosting.Contracts.HostingOptions>() ?? new Hosting.Contracts.HostingOptions(), sp.GetRequiredService<ILogger<RemoteHostTrust>>()));
        services.AddSingleton<IHostRegistry>(sp => sp.GetRequiredService<HostRegistry>());
        services.AddSingleton<IHostRegistryStartup>(sp => sp.GetRequiredService<HostRegistry>());
        services.AddLiveTopic<Live.HostsTopic>();

        // Remote host pairing (IHO §8): codes, the pair request, the certificate from the site CA.
        services.AddSingleton(sp => new RemoteHostPairing(sp.GetRequiredService<IPairingRepository>(), sp.GetRequiredService<HostRegistry>(),
            sp.GetRequiredService<Secrets.Contracts.ISiteCertificateService>(), sp.GetService<Hosting.Contracts.HostingOptions>() ?? new Hosting.Contracts.HostingOptions(),
            sp.GetService<Audit.Contracts.IAuditSink>() ?? new Audit.Contracts.LoggingAuditSink(sp.GetRequiredService<ILogger<Audit.Contracts.LoggingAuditSink>>()),
            sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<ILogger<RemoteHostPairing>>(), sp.GetService<Hosting.Contracts.IRemoteHostListener>()));
        return services;
    }
}
