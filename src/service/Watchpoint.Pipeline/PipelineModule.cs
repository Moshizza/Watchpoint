using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Time;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.Log;
using Watchpoint.Pipeline.Internal.Nats;
using Watchpoint.Pipeline.Internal.Operations;
using Watchpoint.Storage.Contracts;
using Watchpoint.Pipeline.Internal.Partitions;
using Watchpoint.Pipeline.Internal.SideEffects;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Pipeline;

/// <summary>Service registration of the pipeline module (spec PIP §3).</summary>
public static class PipelineModule
{
    /// <summary>The name of the readiness health check: NATS connected and streams present.</summary>
    public const string HealthCheckName = "pipeline-log";

    /// <summary>
    /// Adds the event log: record kind registry, log writer and reader, durable consumers, stream provisioning
    /// (<see cref="IEventLogSetup"/>, run by the host at start-up), the readiness health check and the registry outbox
    /// publisher (<see cref="IRegistryOutboxLifecycle"/>, started by the host at start-up phase <c>Runtime</c>, after
    /// storage migrations; appends the registry's <c>registry.changed</c> records, PIP §5.5). Adds the ingest
    /// (<see cref="IObservationIngest"/>, validated against the registry and the type catalogue), the partition
    /// workers (<see cref="IPartitionDispatcher"/>; modules register <see cref="IPartitionSubscriber"/>s), the
    /// side-effect queue and <see cref="IPipelineLifecycle"/>, which the host runs at start-up and shutdown. The host
    /// registers the <see cref="EventLogEndpoint"/>; settings come from the <c>Log</c>, <c>Ingest</c> and
    /// <c>SideEffects</c> sections.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration root.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="InvalidOperationException">A setting is out of range.</exception>
    public static IServiceCollection AddWatchpointPipeline(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        return services.AddPipeline(PipelineOptions.FromConfiguration(configuration), IngestOptions.FromConfiguration(configuration));
    }

    internal static IServiceCollection AddPipeline(this IServiceCollection services, PipelineOptions options, IngestOptions? ingest = null)
    {
        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<PipelineMetrics>();
        services.AddSingleton<IPipelineStatistics, PipelineStatisticsSource>();
        services.AddSingleton<IEventLogWriteStatus>(sp => sp.GetRequiredService<PipelineMetrics>().Writes);
        services.AddSingleton<ILogRecordTypeRegistry>(_ => CreateRegistry());
        services.AddSingleton<NatsConnectionProvider>();
        services.AddSingleton<IEventLogConnectionOptions, EventLogConnectionOptions>();
        services.AddSingleton<NatsLogBroker>();
        services.AddSingleton<ILogBroker>(sp => sp.GetRequiredService<NatsLogBroker>());
        services.AddSingleton<IEventLogStatistics>(sp => new EventLogStatisticsSource(
            sp.GetRequiredService<NatsLogBroker>(), sp.GetRequiredService<PipelineOptions>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IEventLogWriter, EventLogWriter>();
        services.AddSingleton<IEventLogReader, EventLogReader>();
        services.TryAddSingleton<IEventLogIdentityStore, InMemoryEventLogIdentityStore>();
        services.AddSingleton<LogWriteProbe>();
        services.AddSingleton<EventLogWatcher>();
        services.AddSingleton<IEventLogIdentity>(sp => sp.GetRequiredService<EventLogWatcher>());
        services.AddSingleton<ILogConsumerFactory, LogConsumerFactory>();
        services.AddSingleton<StreamProvisioner>();
        services.AddSingleton<IEventLogSetup>(sp => sp.GetRequiredService<StreamProvisioner>());
        services.AddHealthChecks().AddCheck<PipelineLogHealthCheck>(HealthCheckName, HealthStatus.Unhealthy, ["ready"]);
        services.TryAddSingleton<ILeaseGate, AlwaysHeldLeaseGate>();
        services.TryAddSingleton<IWorkOwnership, SingleNodeWorkOwnership>();
        services.TryAddSingleton<IRegistryRecordLimit, RegistryRecordLimit>();
        services.AddSingleton<RegistryOutboxPublisher>();
        services.AddSingleton<IRegistryOutboxLifecycle>(sp => sp.GetRequiredService<RegistryOutboxPublisher>());

        // Ingest (spec PIP §7–§9).
        services.AddSingleton(ingest ?? new IngestOptions());
        services.TryAddSingleton<IIngestDirectory, RegistryIngestDirectory>();
        services.AddSingleton<ObservationValidator>();
        services.AddSingleton<SideEffectQueue>();
        services.AddSingleton<ISideEffectQueue>(sp => sp.GetRequiredService<SideEffectQueue>());
        services.AddSingleton(sp => new RecordsAside(
            // Without the registry there is nothing to compare, and no directory.
            sp.GetService<IRegistryCatchUp>() is null ? null : sp.GetRequiredService<IIngestDirectory>(), sp.GetService<IRegistryCatchUp>(), sp.GetRequiredService<ILogRecordTypeRegistry>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<RecordsAside>>()));
        services.AddSingleton<IRecordsAside>(sp => sp.GetRequiredService<RecordsAside>());
        services.AddSingleton(sp => new PersonalValues(sp.GetRequiredService<PersonalData>, sp.GetRequiredService<IIngestDirectory>, sp.GetService<IPersonalDataLimit>()));
        services.AddSingleton<PartitionRouter>();
        services.AddSingleton<IPartitionDispatcher>(sp => sp.GetRequiredService<PartitionRouter>());
        services.AddSingleton<IPipelineLifecycle>(sp =>
        {
            // In a cluster the node also takes the observations and operations of the others, whether it has connections or not (spec PIP §8.1, §8.3).
            _ = Lanes(sp);
            _ = sp.GetRequiredService<PartitionOperations>();
            return sp.GetRequiredService<PartitionRouter>();
        });
        services.AddSingleton(sp => new DeletedTargetPurge(
            sp.GetService<IRegistryReader>(), sp.GetRequiredService<PartitionRouter>(), sp.GetRequiredService<IIngestDirectory>(),
            sp.GetRequiredService<ILogger<DeletedTargetPurge>>()));
        services.AddHostedService(sp => sp.GetRequiredService<DeletedTargetPurge>());
        services.TryAddSingleton<IObservationTransport, NatsObservationTransport>();
        services.TryAddSingleton<IPartitionBroadcast, NatsPartitionBroadcast>();
        services.TryAddSingleton<INodeCalls, NatsNodeCalls>();
        services.TryAddSingleton<IOperationTransport, NatsOperationTransport>();
        services.AddSingleton(sp => new PartitionOperations(
            sp.GetRequiredService<PartitionRouter>(), sp.GetRequiredService<IWorkOwnership>(), sp.GetRequiredService<IOperationTransport>(),
            sp.GetRequiredService<IEventLogReader>(), sp.GetServices<IPartitionOperationHandler>, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PartitionOperations>>()));
        services.AddSingleton<IPartitionOperations>(sp => sp.GetRequiredService<PartitionOperations>());
        services.AddSingleton<ObservationIntake>();
        services.AddSingleton<ObservationLanes>();
        services.AddSingleton(sp => new IngestService(
            sp.GetRequiredService<ObservationValidator>(), sp.GetRequiredService<PartitionRouter>(), sp.GetRequiredService<IngestOptions>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<PipelineMetrics>(), sp.GetServices<IIngestFloodingListener>(),
            sp.GetRequiredService<ILogger<IngestService>>(),
            Lanes(sp)));
        services.AddSingleton<IObservationIngest>(sp => sp.GetRequiredService<IngestService>());
        return services;
    }

    /// <summary>The lanes of a cluster; a single node has none.</summary>
    private static ObservationLanes? Lanes(IServiceProvider services) =>
        services.GetRequiredService<IWorkOwnership>().IsClustered ? services.GetRequiredService<ObservationLanes>() : null;

    /// <summary>A registry holding the M1 record kinds (spec PIP §5.3).</summary>
    internal static ILogRecordTypeRegistry CreateRegistry()
    {
        var json = WatchpointJson.Create(JsonProfile.Log, PipelineJsonContext.Default);
        var registry = new LogRecordTypeRegistry();
        registry.Register(RecordKinds.Property, 1, (JsonTypeInfo<PropertyRecordBody>)json.GetTypeInfo(typeof(PropertyRecordBody)));
        registry.Register(RecordKinds.PropertyCleared, 1, (JsonTypeInfo<PropertyClearedBody>)json.GetTypeInfo(typeof(PropertyClearedBody)));
        registry.Register(RecordKinds.Event, 1, (JsonTypeInfo<EventRecordBody>)json.GetTypeInfo(typeof(EventRecordBody)));
        registry.Register(RecordKinds.Health, 1, (JsonTypeInfo<HealthRecordBody>)json.GetTypeInfo(typeof(HealthRecordBody)));
        registry.Register(RecordKinds.RegistryChanged, 1, (JsonTypeInfo<RegistryChangedBody>)json.GetTypeInfo(typeof(RegistryChangedBody)));
        return registry;
    }
}
