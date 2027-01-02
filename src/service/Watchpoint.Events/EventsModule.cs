using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Events.Internal.Export;
using Watchpoint.Events.Internal.Live;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Events;

/// <summary>Registration of the events module (spec EVT).</summary>
public static class EventsModule
{
    /// <summary>Adds the events module: catalogue, publisher, health deriver, journal, live topic and export.</summary>
    /// <param name="services">The services.</param>
    /// <param name="exportDirectory">The folder for temporary export files.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointEvents(this IServiceCollection services, string exportDirectory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(exportDirectory);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<EventsMetrics>();
        services.AddSingleton(sp =>
        {
            var catalogue = new SystemEventCatalogue();
            InitialCatalogue.Register(catalogue);
            foreach (var definition in sp.GetServices<SystemEventDefinition>())
            {
                catalogue.Register(definition);
            }

            return catalogue;
        });
        services.AddSingleton<ISystemEventCatalogue>(sp => sp.GetRequiredService<SystemEventCatalogue>());
        services.AddSingleton<IScriptEventCatalogue>(sp => sp.GetRequiredService<SystemEventCatalogue>());
        services.AddSingleton<IScriptEvents, ScriptEvents>();
        services.AddSingleton<ISystemEventPublisher, SystemEventPublisher>();
        services.AddSingleton<Watchpoint.State.Contracts.ILostRecordsReport, LostRecordsSystemEvent>();
        services.AddSingleton<Watchpoint.Pipeline.Contracts.ILogReplacedReport, LogReplacedSystemEvent>();
        services.AddSingleton<Watchpoint.Identity.Contracts.ISystemEventSink, IdentitySystemEventSink>();
        services.AddSingleton<IEventTypeLister, EventTypeLister>();
        services.AddSingleton<IServerAvailability, StateServerAvailability>();
        services.AddSingleton<IPartitionSubscriber, HealthEventDeriver>();
        services.AddSingleton<OperatorNotes>();
        services.AddSingleton<IEventJournal, EventJournal>();
        services.AddSingleton<IEventReader, EventReader>();
        services.AddSingleton<IEventSourceResolver, RegistryEventSourceResolver>();
        services.AddSingleton<RecordProjector>();
        services.AddSingleton<UnstoredEvents>();
        services.AddSingleton<EventsTopic>();
        services.AddLiveTopic<EventsLiveTopic>();
        services.AddSingleton<IPartitionSubscriber, LiveEventSubscriber>();
        services.AddHostedService<SystemStreamFeeder>();
        services.AddSingleton<EventExporter>();
        services.AddSingleton<ITitleTexts, TitleTexts>();
        services.AddSingleton(sp => new ExportFiles(exportDirectory, sp.GetRequiredService<TimeProvider>()));
        services.AddHostedService(sp => sp.GetRequiredService<ExportFiles>());
        services.AddSingleton(sp => new EventExportService(
            sp.GetRequiredService<EventExporter>(), sp.GetRequiredService<IJobRegistry>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<EventExportService>>(), sp.GetRequiredService<ExportFiles>(),
            sp.GetRequiredService<Internal.Privacy.EventAccessAudit>()));
        services.AddSingleton<Internal.Privacy.EventAccessAudit>();
        services.AddSingleton<Watchpoint.Audit.Contracts.IAuditQueueStatistics>(sp => sp.GetRequiredService<Internal.Privacy.EventAccessAudit>());
        services.AddSingleton<Internal.Privacy.SubjectRequests>();
        services.TryAddSingleton(sp => new Internal.Privacy.ErasureProof(
            (token, session) => sp.GetRequiredService<Watchpoint.Identity.Contracts.IAuthenticationService>().ValidateStepUp(token, session), sp.GetRequiredService<TimeProvider>()));
        return services;
    }
}

/// <summary>Reads the server availability of a device from the state store.</summary>
internal sealed class StateServerAvailability(IStateReader state) : IServerAvailability
{
    public bool? IsServerUnavailable(Guid entity) => state.Get(entity).TryGetValue(out var s, out _) ? s.ServerUnavailable : null;
}
