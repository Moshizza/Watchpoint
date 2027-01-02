using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.History;
using Watchpoint.Automations.Internal.Live;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Commands.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Automations;

/// <summary>Registration of the automations module (spec AUT).</summary>
public static class AutomationsModule
{
    /// <summary>
    /// Registers the documents of automations, their checks and their publishing. Needs configuration, storage, model, registry, expressions,
    /// scheduling, identity and rights.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointAutomations(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddModuleStorage<AutomationsDbContext>(AutomationsDbContext.ModuleName, p => p.Add<AutomationsPostgresDbContext>("postgres"));
        services.AddSingleton<IAutomationStore, AutomationStore>();
        services.AddSingleton<SiteTypes>();
        services.AddSingleton<FlowCompiler>();
        services.AddSingleton<IdentityCheck>();
        services.AddSingleton<AutomationCalendars>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICalendarReferenceProvider, AutomationCalendars>(sp => sp.GetRequiredService<AutomationCalendars>()));
        services.AddSingleton<IConfigModuleDocuments, AutomationDocuments>();
        services.AddSingleton<IConfigApplier, AutomationApplier>();

        // Triggers (AUT §6): the requests are written in the partitions of the devices.
        services.AddSingleton<AutomationCatalog>();
        services.AddConfigurationPart(ConfigurationParts.Automations, (sp, ct) => sp.GetRequiredService<AutomationCatalog>().LoadAsync(ct));
        services.AddSingleton<SiteZone>();
        services.AddSingleton<PersonalValues>();
        services.AddSingleton<TriggerDevice>();
        services.AddSingleton<TriggerPositions>();
        services.AddSingleton<ISnapshotParticipant>(sp => sp.GetRequiredService<TriggerPositions>());
        services.AddSingleton<Func<ICommandService>>(sp => sp.GetRequiredService<ICommandService>);
        services.AddSingleton<Func<IAutomationEffects>>(sp => sp.GetRequiredService<IAutomationEffects>);
        services.AddSingleton<IPartitionSubscriber, AutomationSubscriber>();

        // Times (AUT §6): the node that fires the time triggers of the site asks for the starts.
        services.AddSingleton<ScheduleTriggers>();

        // The engine (AUT §7): on the node that holds the lease; the runs are known on every node.
        services.AddSingleton(sp => AutomationsOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        services.TryAddSingleton<ILeaseGate, AlwaysHeldLeaseGate>();
        services.AddSingleton<RunStore>();
        services.AddSingleton<AutomationMetrics>();
        services.AddSingleton<IEngineSnapshotStore, EngineSnapshotStore>();
        services.AddSingleton<RunJournal>();
        services.AddSingleton<CameraFinder>();
        services.AddSingleton<SignedIn>();
        services.AddSingleton<CameraSteps>();
        services.AddSingleton<ScreenPanels>();
        services.AddSingleton<AutomationEngine>();
        services.AddSingleton<IAutomationFaults, AutomationFaultFinder>();
        services.AddSingleton<IRunHistoryStore, RunHistoryStore>();
        services.AddSingleton<RunHistoryWriter>();
        services.AddSingleton<MaintenanceTriggers>();
        services.AddSingleton<ScriptEventTriggers>();
        services.AddSingleton<IEventKindUses, AutomationEventKinds>();
        services.AddSingleton<AutomationService>();
        services.AddHostedService(sp => sp.GetRequiredService<AutomationService>());
        services.AddSingleton<IOutsideWork>(sp => sp.GetRequiredService<AutomationService>());

        // Starts by hand and the end of runs (AUT §7.6), on every node.
        services.AddSingleton<AutomationControl>();
        services.AddSingleton<OperatorQuestions>();
        services.AddSingleton<Internal.Trial.DryRun>();
        services.AddSingleton<DryRuns>();
        services.AddSingleton<IAutomationStarts, AutomationStarts>();
        services.AddSingleton<AutomationHooks>();

        // What open screens follow (AUT §10), on every node.
        services.AddLiveTopic<RunsTopic>();
        services.AddLiveTopic<TasksTopic>();
        services.AddSingleton<ScreenPopups>();
        services.AddSingleton<ILivePopupSource>(sp => sp.GetRequiredService<ScreenPopups>());
        return services;
    }

    /// <summary>
    /// Makes the records known and loads the published automations; the host calls it after the schema migrations and before the log is replayed.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    public static Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        AutomationRecords.Register(services.GetRequiredService<ILogRecordTypeRegistry>());

        // Follows what is shown from the start of the node, before anybody is connected.
        _ = services.GetRequiredService<ScreenPopups>();
        return services.GetRequiredService<AutomationCatalog>().LoadAsync(cancellationToken);
    }

    /// <summary>Registers the times of the automations with <see cref="IAutomationTimes"/>; the host calls it on the node that says when a time has come, now and then.</summary>
    /// <param name="services">The service provider.</param>
    public static void RegisterTimes(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<ScheduleTriggers>().Register();
    }

    /// <summary>Lets the engine begin; the host calls it when the partitions run.</summary>
    /// <param name="services">The service provider.</param>
    public static void Start(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<AutomationService>().Begin();
    }
}
