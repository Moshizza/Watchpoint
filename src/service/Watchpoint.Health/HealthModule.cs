using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Health.Internal.Bundle;
using Watchpoint.Health.Internal.Capacity;
using Watchpoint.Health.Internal.Collectors;
using Watchpoint.Health.Internal.History;
using Watchpoint.Health.Internal.Sources;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Health;

/// <summary>Registration of the health module (spec HLT).</summary>
public static class HealthModule
{
    /// <summary>
    /// Registers storage, the collectors (each reads its optional source: a category whose module is absent has no
    /// source and no items), the evaluator, the node monitor, the cluster aggregation, the history, the capacity
    /// advisor, the diagnostic bundle, the live topic <c>health</c> and the background loops. Needs an
    /// <see cref="IHealthEnvironment"/>, events, audit, identity, API and storage.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="bundleDirectory">Where built diagnostic bundles are kept (node data directory).</param>
    /// <param name="volumes">The data volumes whose free space is watched (data, logs, event log).</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointHealth(this IServiceCollection services, string bundleDirectory, IReadOnlyList<string>? volumes = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(bundleDirectory);
        services.AddModuleStorage<HealthDbContext>(HealthDbContext.ModuleName, providers => providers.Add<HealthPostgresDbContext>("postgres"));
        services.TryAddSingleton(TimeProvider.System);
        // Between nodes on core NATS when the event log is configured; in process otherwise (tests, tools).
        services.TryAddSingleton<IHealthSnapshotChannel>(sp => sp.GetService<IEventLogConnectionOptions>() is { } nats
            ? new NatsHealthSnapshotChannel(() => nats.Create("watchpoint-health"), Self(sp).Id, sp.GetRequiredService<ILogger<NatsHealthSnapshotChannel>>())
            : new LocalHealthSnapshotChannel());
        services.AddHostedService<SnapshotChannelService>();
        services.TryAddSingleton<INodeResourceSource>(sp => new ProcessResourceSource(volumes ?? [bundleDirectory], sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IDatabaseHealthSource, DatabaseHealthSource>();

        services.AddSingleton<IHealthCollector>(sp => new NodeResourcesCollector(Self(sp), sp.GetService<INodeResourceSource>(), sp.GetService<INodeLoadSource>()));
        services.AddSingleton<IHealthCollector>(sp => new ClockCollector(Self(sp), sp.GetService<IClockOffsetSource>()));
        services.AddSingleton<IHealthCollector>(sp => new SystemClockCollector(Self(sp), sp.GetService<ISystemClockSource>()));
        services.AddSingleton<IHealthCollector>(sp => new LicenceCountCollector(Self(sp), sp.GetService<ILicenceCountSource>()));
        services.AddSingleton<IHealthCollector>(sp => new DatabaseCollector(sp.GetService<IDatabaseHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new HistoryJobsCollector(sp.GetService<IHistoryJobsHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new HistoryPassCollector(Self(sp), sp.GetService<IHistoryJobsHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new EventLogCollector(sp.GetService<IEventLogHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new ClusterNodesCollector(sp.GetService<IClusterHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new LogLeaderCollector(Self(sp), sp.GetService<IClusterHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new EventLogWritingCollector(Self(sp), sp.GetService<IEventLogHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new FirstNodeCollector(Self(sp), sp.GetService<IClusterHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new DrainedNodeCollector(Self(sp), sp.GetService<IClusterHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new PipelineCollector(Self(sp), sp.GetService<IPipelineHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new IntegrationsCollector(sp.GetService<IIntegrationHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new VideoCollector(sp.GetService<IVideoHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new FederationCollector(sp.GetService<IFederationHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new ScriptsCollector(sp.GetService<IScriptHostHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new PdfCollector(Self(sp), sp.GetService<IPdfHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new ExportFolderCollector(Self(sp), sp.GetService<IExportFolderHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new FilesCollector(sp.GetService<IFilesHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new FileCopiesCollector(Self(sp), sp.GetService<IFilesHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new SecurityCollector(Self(sp), sp.GetService<ISecurityHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new LicenceCollector(sp.GetService<ILicenceHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new BackupsCollector(sp.GetService<IBackupHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new AutomationsCollector(sp.GetService<IAutomationHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new ConfigurationCollector(Self(sp), sp.GetService<ICalendarHealthSource>(), sp.GetService<IConfigurationRevisions>(), sp.GetService<ISiteHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new NotificationsCollector(sp.GetService<INotificationHealthSource>()));
        services.AddSingleton<IHealthCollector>(sp => new AlarmNotifierCollector(sp.GetService<IAlarmNotifierHealthSource>()));

        services.TryAddSingleton<HealthThresholdsStore>();
        services.AddConfigurationPart(ConfigurationParts.Health, (sp, ct) => sp.GetRequiredService<HealthThresholdsStore>().LoadAsync(ct));
        services.TryAddSingleton(sp => new ThresholdEvaluator(() => sp.GetRequiredService<HealthThresholdsStore>().Current));
        services.TryAddSingleton<IHealthHistoryStore, HealthHistoryStore>();
        services.TryAddSingleton(sp => new HealthHistory(sp.GetRequiredService<IHealthHistoryStore>()));
        services.AddSingleton<IHealthSnapshotObserver>(sp => sp.GetRequiredService<HealthHistory>());
        services.AddSystemEvents(HealthEventKinds.Definitions);
        services.AddSingleton<IHealthTransitionSink>(sp => new SystemEventTransitionSink(sp.GetRequiredService<ISystemEventPublisher>(),
            sp.GetRequiredService<ILogger<SystemEventTransitionSink>>(), sp.GetRequiredService<TimeProvider>()));
        // One node of a cluster reports the site-wide items; without a cluster every lease is held.
        services.TryAddSingleton(sp => new SiteHealthReporter(Self(sp), sp.GetService<ILeaseGate>() ?? new AlwaysHeldLeaseGate(),
            sp.GetRequiredService<IHealthSnapshotChannel>(), () => sp.GetRequiredService<IHealthEnvironment>().Members, sp.GetRequiredService<ThresholdEvaluator>(),
            sp.GetRequiredService<ISystemEventPublisher>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<SiteHealthReporter>>()));
        services.TryAddSingleton(sp => new NodeHealthMonitor(Self(sp), sp.GetServices<IHealthCollector>(), sp.GetRequiredService<ThresholdEvaluator>(),
            sp.GetRequiredService<IHealthSnapshotChannel>(), sp.GetServices<IHealthTransitionSink>(), sp.GetServices<IHealthSnapshotObserver>(),
            sp.GetRequiredService<ILogger<NodeHealthMonitor>>(), sp.GetRequiredService<SiteHealthReporter>()));
        services.TryAddSingleton(sp => new ClusterHealthAggregator(sp.GetRequiredService<IHealthSnapshotChannel>(), () => sp.GetRequiredService<IHealthEnvironment>().Members));
        services.TryAddSingleton(sp => new CapacityAdvisor(sp.GetRequiredService<IHealthHistoryStore>(), () => sp.GetRequiredService<IHealthEnvironment>().Members,
            CapacityTable.Default, sp.GetRequiredService<ILogger<CapacityAdvisor>>()));

        services.TryAddSingleton<IDiagnosticBundleStore>(new DirectoryBundleStore(bundleDirectory));
        services.TryAddSingleton(sp => new DiagnosticBundleBuilder(sp.GetServices<IDiagnosticPartSource>(), sp.GetRequiredService<IDiagnosticBundleStore>(),
            sp.GetRequiredService<IAuditSink>(), () => Context(sp.GetRequiredService<IHealthEnvironment>()), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<DiagnosticBundleBuilder>>()));

        services.TryAddSingleton<HealthService>();
        services.TryAddSingleton<IHealthReader>(sp => sp.GetRequiredService<HealthService>());
        services.TryAddSingleton<HealthLiveState>();
        services.AddLiveTopic<HealthTopic>();
        services.TryAddSingleton<HealthStartGate>();
        services.AddHostedService<HealthLoops>();
        return services;
    }

    /// <summary>
    /// Loads the thresholds document; the host calls it after the schema migrations.
    /// </summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        await services.GetRequiredService<HealthThresholdsStore>().LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lets the health loops start; the host calls it at the end of its start-up. Before that the streams, the thresholds and
    /// the licence are not loaded: an earlier snapshot would report faults that do not exist and raise their system events.
    /// </summary>
    /// <param name="services">The node service provider.</param>
    public static void Start(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<HealthStartGate>().Open();
    }

    /// <summary>Starts and stops the snapshot channel when it runs in the background (NATS).</summary>
    private sealed class SnapshotChannelService(IHealthSnapshotChannel channel) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => channel is IHostedService hosted ? hosted.StartAsync(cancellationToken) : Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => channel is IHostedService hosted ? hosted.StopAsync(cancellationToken) : Task.CompletedTask;
    }

    private static HealthNode Self(IServiceProvider sp) => sp.GetRequiredService<IHealthEnvironment>().Self;

    private static DiagnosticContext Context(IHealthEnvironment environment) => new(environment.SiteId, environment.Version, environment.Members);
}
