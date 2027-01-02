using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Alarms.Live;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Alarms;

/// <summary>Registration of the alarms module (spec ALM).</summary>
public static class AlarmsModule
{
    /// <summary>Loads the stored rules, restores the priority bands, installs the default rules and the action identity. The host runs it once the schema is migrated.</summary>
    /// <param name="services">The service provider.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    public static Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return LoadCoreAsync(services, cancellationToken);
    }

    private static async Task LoadCoreAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<AlarmRuleLoader>().StartAsync(cancellationToken).ConfigureAwait(false);
        RegisterObjectTypes(services);
        if (services.GetService<IFileCategories>() is { } categories)
        {
            AlarmAttachments.Register(categories);
        }

        // ALM §15: the action identity exists from the first start (a failure is logged; the first command action tries again).
        if (services.GetService<Internal.Actions.AlarmActionIdentity>() is { Available: true } identity)
        {
            try
            {
                await identity.GetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                AlarmsLog.ActionIdentityFailed(services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Watchpoint.Alarms"), ex);
            }
        }
    }

    /// <summary>Registers the <c>alarms.*</c> configuration object types (CFG §4) when the configuration module is installed.</summary>
    /// <param name="services">The node service provider.</param>
    private static void RegisterObjectTypes(IServiceProvider services)
    {
        if (services.GetService<IConfigObjectTypeRegistry>() is not { } registry)
        {
            return;
        }

        var rules = services.GetRequiredService<AlarmRuleService>();
        IConfigurableObjectType[] types =
        [
            new AlarmProcedureObjectType(services.GetRequiredService<Internal.Procedures.ProcedureService>(), services.GetRequiredService<Internal.Actions.RuleAutomations>()),
            new AlarmRuleObjectType(rules, services.GetRequiredService<Internal.Actions.RuleAutomations>()),
            new AlarmOverrideObjectType(rules),
            new AlarmSettingsObjectType(services.GetRequiredService<PriorityBands>()),
        ];
        foreach (var type in types.Where(t => registry.Find(t.Type) is null))
        {
            registry.Register(type);
        }
    }

    /// <summary>Stores the rules and overrides in the module schema (<c>wp_alarms</c>) instead of memory.</summary>
    /// <param name="services">The services.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointAlarmsStorage(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddModuleStorage<AlarmsDbContext>(AlarmsDbContext.ModuleName, p => p.Add<AlarmsPostgresDbContext>("postgres"));
        services.RemoveAll<IAlarmRuleStore>();
        services.AddSingleton<IAlarmRuleStore, EfAlarmRuleStore>();
        services.RemoveAll<IProcedureStore>();
        services.AddSingleton<IProcedureStore, EfProcedureStore>();
        services.RemoveAll<IAlarmConfigWriter>();
        services.AddSingleton<IAlarmConfigWriter, EfAlarmConfigWriter>();
        services.RemoveAll<AlarmWrites>();
        services.AddSingleton(sp => new AlarmWrites(sp.GetRequiredService<IAlarmConfigWriter>(), sp.GetRequiredService<IConfigurationWriter>()));
        services.AddConfigurationPart(ConfigurationParts.Alarms, async (sp, ct) =>
        {
            await sp.GetRequiredService<TemplateStates>().ForgetAsync(ct).ConfigureAwait(false);
            await sp.GetRequiredService<AlarmRuleLoader>().ReadAsync(ct).ConfigureAwait(false);
        });
        return services;
    }

    /// <summary>
    /// Adds the rule evaluation of the alarms module (T2.09): the scope and override resolvers, the registry and state sources, and the
    /// partition subscriber (order 300). The host registers an <see cref="ICalendarProbe"/> over the scheduling module; the lifecycle
    /// (<c>IAlarmRequestSink</c>) comes with T2.10 — until then requests are dropped. The host also registers an <see cref="IAlarmAuthorizer"/>:
    /// there is no stand-in for it.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="tickBudget">The most (rule, device) pairs a tick evaluates (<c>Alarms:TickBudget</c>).</param>
    /// <param name="notifyMaxAge">After how long a notification of a closed alarm is no longer sent (<c>Alarms:NotifyMaxAge</c>); 1 h by default.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointAlarms(this IServiceCollection services, int tickBudget = 5000, TimeSpan? notifyMaxAge = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<RuleSet>();
        services.TryAddSingleton<AlarmRecordCodec>();
        services.TryAddSingleton<AlarmAudit>();
        services.AddSingleton<Watchpoint.Audit.Contracts.IAuditQueueStatistics>(sp => sp.GetRequiredService<AlarmAudit>());
        services.TryAddSingleton<AlarmRuntime>();
        services.TryAddSingleton<PriorityBands>();
        services.TryAddSingleton<IAlarmRuleStore, InMemoryAlarmRuleStore>();
        services.TryAddSingleton<IProcedureStore, InMemoryProcedureStore>();
        services.TryAddSingleton<Internal.Procedures.ProcedureService>();
        services.TryAddSingleton<Internal.Procedures.IProcedureCatalog>(sp => sp.GetRequiredService<Internal.Procedures.ProcedureService>());
        services.TryAddSingleton<Internal.Procedures.IAlarmContactDirectory, Internal.Procedures.RegistryContactDirectory>();
        services.TryAddSingleton<IRuleEnvironment, SiteRuleEnvironment>();
        services.TryAddSingleton<RuleCompiler>();
        services.TryAddSingleton<AlarmRuleService>();
        services.TryAddSingleton<IDefaultRuleDemand, SiteDefaultRuleDemand>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAlarmRuleTemplateSource, StandardRuleTemplates>());
        services.TryAddSingleton<TemplateStates>();
        services.TryAddSingleton<TemplateInstaller>();
        services.AddSingleton<IHostedService, TemplateInstallTrigger>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Watchpoint.Scheduling.Contracts.ICalendarReferenceProvider, Internal.Rules.RuleCalendars>());
        services.TryAddSingleton<IAlarmNotifyActions, Internal.Rules.RuleNotifyActions>();
        services.AddSingleton<IHostedService, RuleCalendarTrigger>();
        services.TryAddSingleton<IEventKindUses, Internal.Rules.RuleEventKinds>();
        services.AddSingleton<IHostedService, RuleEventKindTrigger>();
        services.AddSingleton<IHostedService, RulePlacesTrigger>();
        services.TryAddSingleton<AlarmRuleLoader>();

        // Configuration (CFG §4, §7.1): the alarms.* object types (registered at load, when the configuration module is installed) and their applier.
        services.TryAddSingleton<IAlarmConfigWriter, StoreAlarmConfigWriter>();
        services.TryAddSingleton(sp => new AlarmWrites(sp.GetRequiredService<IAlarmConfigWriter>()));
        services.TryAddSingleton<AlarmSettings>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigApplier, AlarmConfigApplier>());
        services.TryAddSingleton<AlarmActionRights>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SiteZone>();
        services.TryAddSingleton<Func<SiteTimeZone>>(sp =>
        {
            var zone = sp.GetRequiredService<SiteZone>();
            return () => zone.Now;
        });
        services.TryAddSingleton<AlarmQuery>();
        services.TryAddSingleton<IAlarmQuery>(sp => sp.GetRequiredService<AlarmQuery>());
        services.TryAddSingleton<IAlarmService, AlarmService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPartitionOperationHandler, AlarmActionHandler>());
        services.TryAddSingleton<IAutomationAlarms, AutomationAlarms>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPartitionOperationHandler, AutomationAlarmHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPartitionOperationHandler, Internal.Actions.AlarmNoteHandler>());
        services.TryAddSingleton(new Internal.Actions.AlarmNotifierOptions(notifyMaxAge ?? Internal.Actions.AlarmNotifierOptions.Default.MaxAge));
        services.TryAddSingleton<Watchpoint.Kernel.Time.ILeaseGate, Watchpoint.Kernel.Time.AlwaysHeldLeaseGate>();
        services.TryAddSingleton<Internal.Actions.AlarmNotifier>();
        services.TryAddSingleton<IAlarmNotifierStatus>(sp => sp.GetRequiredService<Internal.Actions.AlarmNotifier>());
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<Internal.Actions.AlarmNotifier>());
        services.TryAddSingleton<IAlarmNotificationHook, LoggingNotificationHook>();
        services.TryAddSingleton<IAlarmHistoryReader, AlarmHistoryReader>();

        // The files of comments (ALM §7.5).
        services.AddSingleton<IFileAccessPolicy, AlarmAttachmentPolicy>();
        services.AddSingleton<IHostedService>(sp => new AlarmAttachmentCleaner(sp.GetRequiredService<AlarmRuntime>(), sp.GetRequiredService<ILeaseGate>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AlarmAttachmentCleaner>>(),
            sp.GetService<IHistoryQueries>(), sp.GetService<IFileStore>(), sp.GetService<IFileReferences>()));
        services.TryAddSingleton<AlarmsTopic>(sp => new AlarmsTopic(sp.GetRequiredService<AlarmRuntime>(), sp.GetRequiredService<AlarmQuery>(),
            sp.GetRequiredService<PriorityBands>(), sp.GetRequiredService<IAlarmAuthorizer>(), sp.GetService<Microsoft.Extensions.Logging.ILogger<AlarmsTopic>>(),
            sp.GetRequiredService<IUserNames>(), sp.GetRequiredService<AlarmActionRights>()));
        services.TryAddSingleton<Internal.Actions.AlarmPopupChannel>();
        services.TryAddSingleton<Internal.Actions.AlarmMetrics>();
        // Built with the runtime, i.e. by the pipeline (the runtime is its subscriber): the handlers (CMD) and the partitions (the
        // pipeline's dispatcher) are resolved when the first action runs, not here, or the host deadlocks building its singletons.
        services.TryAddSingleton(sp => new Internal.Actions.AlarmActionRunner(sp.GetServices<Internal.Actions.IAlarmActionHandler>, sp.GetRequiredService<IAlarmPartitions>,
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<Internal.Actions.AlarmMetrics>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Internal.Actions.AlarmActionRunner>>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Internal.Actions.IAlarmActionHandler, Internal.Actions.PopupActionHandler>());

        // Command actions need CMD and the identity directory; without them the kind is ignored with a warning like the later modules' kinds.
        services.TryAddSingleton(sp => new Internal.Actions.AlarmActionIdentity(sp.GetRequiredService<IAlarmRuleStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Internal.Actions.AlarmActionIdentity>>(), () => sp.GetService<Watchpoint.Identity.Contracts.IUserDirectory>()));
        services.TryAddSingleton<Internal.Actions.IAlarmActionIdentity>(sp => sp.GetRequiredService<Internal.Actions.AlarmActionIdentity>());
        // CMD is resolved when the first command action runs: it depends on the pipeline, whose subscribers include the alarm runtime.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Internal.Actions.IAlarmActionHandler, Internal.Actions.CommandActionHandler>(sp =>
            new Internal.Actions.CommandActionHandler(sp.GetRequiredService<Internal.Actions.IAlarmActionIdentity>(), () => sp.GetService<Watchpoint.Commands.Contracts.ICommandService>())));
        foreach (var kind in new[] { AlarmActionKind.Snapshot, AlarmActionKind.Bookmark })
        {
            services.AddSingleton<Internal.Actions.IAlarmActionHandler>(sp =>
                new Internal.Actions.VideoActionHandler(kind, sp.GetRequiredService<Internal.Actions.IAlarmActionIdentity>(), sp.GetService<IAlarmVideoActions>));
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<Internal.Actions.IAlarmActionHandler, Internal.Actions.AutomationActionHandler>(sp =>
            new Internal.Actions.AutomationActionHandler(sp.GetRequiredService<Internal.Actions.IAlarmActionIdentity>(), sp.GetService<IAlarmAutomations>)));
        services.TryAddSingleton(sp => new Internal.Actions.RuleAutomations(sp.GetService<IAlarmAutomations>()));
        services.TryAddSingleton<IAlarmAutomationUses, Internal.Actions.AutomationUses>();
        services.AddSingleton<ILiveTopic>(sp => sp.GetRequiredService<AlarmsTopic>());
        services.TryAddSingleton(sp => new AlarmPopups(sp.GetRequiredService<AlarmRuntime>(), sp.GetRequiredService<Internal.Service.AlarmActionRights>,
            sp.GetRequiredService<Internal.Actions.AlarmPopupChannel>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<ISessionRegistry>()));
        services.AddSingleton<ILivePopupSource>(sp => sp.GetRequiredService<AlarmPopups>());
        services.AddHostedService<FollowAlarmPopups>();
        services.TryAddSingleton<IAlarmRequestSink, RuntimeSink>();
        services.TryAddSingleton<IAlarmPartitions, PipelineAlarmPartitions>();
        services.AddSingleton<IDeviceFactsSource, RegistryDeviceFactsSource>();
        services.AddSingleton<IAlarmDeviceSource, StateDeviceSource>();
        services.AddSingleton<ScopeResolver>();
        services.TryAddSingleton<RuleTools>();
        services.AddSingleton<OverrideResolver>();
        services.AddSingleton<AlarmEvaluators>(sp => new AlarmEvaluators(() => new RuleEvaluator(
            () => sp.GetRequiredService<RuleSet>().Index, sp.GetRequiredService<ScopeResolver>(), sp.GetRequiredService<OverrideResolver>(),
            sp.GetRequiredService<IDeviceFactsSource>(), sp.GetRequiredService<IAlarmDeviceSource>(), sp.GetRequiredService<ICalendarProbe>(),
            sp.GetRequiredService<Func<SiteTimeZone>>(), tickBudget, onEvicted: (rule, _) => AlarmsLog.CompositeEvicted(
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Watchpoint.Alarms"),
                sp.GetRequiredService<RuleSet>().Index.Rules.FirstOrDefault(r => r.Rule.Id == rule)?.Rule.Key ?? rule.ToString()))));
        services.TryAddSingleton<GlobalSystemAlarmLog>();
        services.TryAddSingleton<ISystemAlarmLog>(sp => sp.GetRequiredService<GlobalSystemAlarmLog>());
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<GlobalSystemAlarmLog>());
        services.TryAddSingleton<SystemAlarmProcessor>();
        services.AddSingleton<IHostedService, SystemAlarmWorker>();
        services.AddSingleton<IPartitionSubscriber, AlarmSubscriber>();
        services.AddSingleton<ISnapshotParticipant, AlarmSnapshot>();
        services.AddSingleton<ISnapshotParticipant, AlarmEvaluationSnapshot>();
        services.AddSingleton<IHostedService>(sp => new RegisterAlarmKinds(sp.GetRequiredService<AlarmRecordCodec>()));
        return services;
    }
}

/// <summary>The compiled rules in force: the index of the current rule-set version, swapped atomically when the rules or the overrides change.</summary>
internal sealed class RuleSet
{
    private volatile Version _current = new(RuleIndex.Empty, new HashSet<Watchpoint.Kernel.Ids.AlarmRuleId>(), false);

    /// <summary>Gets the index of the current version.</summary>
    public RuleIndex Index => _current.Index;

    /// <summary>Gets whether a rule set was loaded: before that, no rule is known to be deleted.</summary>
    public bool Loaded => _current.Loaded;

    /// <summary>Swaps in a new version.</summary>
    /// <param name="index">The index.</param>
    /// <param name="known">Every stored rule, including those that failed to compile; defaults to the rules of the index.</param>
    public void Replace(RuleIndex index, IReadOnlySet<Watchpoint.Kernel.Ids.AlarmRuleId>? known = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        _current = new Version(index, known ?? index.Rules.Select(r => r.Rule.Id).ToHashSet(), true);
    }

    /// <summary>Whether a rule was deleted: the rule set is loaded and does not store it (a rule that failed to compile is still stored).</summary>
    /// <param name="rule">The rule.</param>
    /// <returns><see langword="true"/> when deleted.</returns>
    public bool IsDeleted(Watchpoint.Kernel.Ids.AlarmRuleId rule) => _current is { Loaded: true } v && !v.Known.Contains(rule) && AutomationRules.Find(rule) is null;

    private sealed record Version(RuleIndex Index, IReadOnlySet<Watchpoint.Kernel.Ids.AlarmRuleId> Known, bool Loaded);
}

internal sealed class RegisterAlarmKinds(AlarmRecordCodec codec) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        codec.Register();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The popups are followed from the start of the node, not from the first screen: somebody whose node was lost comes here and sees what they missed.</summary>
internal sealed class FollowAlarmPopups(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        services.GetRequiredService<AlarmPopups>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The notification hook without NOT: logs what would be sent (event 2602).</summary>
internal sealed class LoggingNotificationHook(Microsoft.Extensions.Logging.ILogger<LoggingNotificationHook> logger) : IAlarmNotificationHook
{
    /// <inheritdoc/>
    public string? PolicyNow(Watchpoint.Kernel.Ids.DeviceId? device) => null;

    /// <inheritdoc/>
    public Task<bool> NotifyAsync(AlarmNotification notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Information))
        {
            var groups = string.Join(",", notification.UserGroups.Select(g => g.Value));
            AlarmsLog.NotificationLogged(logger, notification.Alarm.Id.Value, notification.Reason, groups);
        }

        return Task.FromResult(true);
    }

    /// <inheritdoc/>
    public Task<bool> SkipAsync(AlarmNotification notification, AlarmNotificationSkip why, CancellationToken ct) => Task.FromResult(true);
}
