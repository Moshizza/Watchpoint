using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal;
using Watchpoint.Rights.Internal.Adapters;
using Watchpoint.Rights.Internal.Catalogue;
using Watchpoint.Audit.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Drift;
using Watchpoint.Rights.Internal.Escalation;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Groups;
using Watchpoint.Rights.Internal.Storage;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Rights;

/// <summary>Registration of the rights module (spec RGT).</summary>
public static class RightsModule
{
    /// <summary>The calendars used when the scheduling module is not installed.</summary>
    public static IRightsCalendars NoCalendarsInstance { get; } = new NoCalendars();

    /// <summary>
    /// Registers the catalogue, the grant store, the evaluator, user groups and the adapters that replace the M1–M2 fallbacks
    /// (<see cref="IPermissionEvaluator"/>, <see cref="ICommandAuthorizer"/>). Needs identity, registry, model, scheduling and storage.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointRights(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddModuleStorage<RightsDbContext>(RightsDbContext.ModuleName, providers => providers.Add<RightsPostgresDbContext>("postgres"));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPermissionCatalogue, PermissionCatalogue>();
        services.TryAddSingleton<IRightsPersistence, EfRightsPersistence>();
        services.TryAddSingleton<GrantStore>();
        services.TryAddSingleton<IGrantStore>(sp => sp.GetRequiredService<GrantStore>());
        services.TryAddSingleton<IRightsUserLookup, DirectoryUserLookup>();
        services.TryAddSingleton<IRightsCalendars, NoCalendars>();
        services.TryAddSingleton(sp => new RightsEvaluator(sp.GetRequiredService<IGrantStore>(), sp.GetRequiredService<IRightsUserLookup>(),
            sp.GetRequiredService<IPermissionCatalogue>(), sp.GetRequiredService<Watchpoint.Registry.Contracts.IRegistryReader>(),
            sp.GetService<Watchpoint.Model.Contracts.ITypeCatalog>(), sp.GetRequiredService<IRightsCalendars>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetServices<IVisibleScopePostFilter>(), sp.GetService<IRightsChangedSink>() ?? (sp.GetService<Watchpoint.Identity.Contracts.ISystemEventSink>() is { } events
                ? new SystemEventRightsChangedSink(events, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SystemEventRightsChangedSink>>())
                : null),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RightsEvaluator>>()));
        services.TryAddSingleton<IRightsEvaluator>(sp => sp.GetRequiredService<RightsEvaluator>());
        services.TryAddSingleton<IUserBulkActions, IdentityBulkActions>();
        services.TryAddSingleton<UserGroupService>();
        services.TryAddSingleton<IUserGroupService>(sp => sp.GetRequiredService<UserGroupService>());
        services.TryAddSingleton<CommandPermissionGenerator>();
        services.TryAddSingleton<ICopyDirectory, DirectoryCopyUsers>();
        services.TryAddSingleton(sp => new EscalationGuard(sp.GetRequiredService<IGrantStore>(), sp.GetRequiredService<IRightsUserLookup>(),
            sp.GetRequiredService<IPermissionCatalogue>(), sp.GetRequiredService<RightsEvaluator>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<EscalationGuard>>()));
        services.TryAddSingleton(sp => new RightsAudit(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RightsAudit>>(),
            sp.GetService<IAuditSink>(), sp.GetService<IAuditActors>()));
        services.AddSingleton<IAuditQueueStatistics>(sp => sp.GetRequiredService<RightsAudit>());
        services.TryAddSingleton<IRightsDelegation, RightsDelegation>();
        services.TryAddSingleton<BeyondGiver>();
        services.TryAddSingleton(sp => new RightsCopyService(sp.GetRequiredService<IGrantStore>(), sp.GetRequiredService<ICopyDirectory>(),
            sp.GetRequiredService<IUserGroupService>(), sp.GetRequiredService<IPermissionCatalogue>(), sp.GetRequiredService<Watchpoint.Registry.Contracts.IRegistryReader>(),
            sp.GetRequiredService<EscalationGuard>(), sp.GetRequiredService<IRightsPersistence>(), sp.GetService<IQuickEdit>, sp.GetService<IVersionService>,
            sp.GetService<IAuditSink>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RightsCopyService>>(),
            sp.GetService<Watchpoint.Configuration.Contracts.IConfigObjectTypeRegistry>(), sp.GetRequiredService<RightsAudit>()));
        services.TryAddSingleton<IRightsCopyService>(sp => sp.GetRequiredService<RightsCopyService>());
        services.TryAddSingleton<IDirectoryRightsMapping>(sp => sp.GetRequiredService<RightsCopyService>());
        services.TryAddSingleton<Watchpoint.Identity.Contracts.IDirectoryMappingTarget>(sp =>
            new DirectoryMappingTarget(sp.GetRequiredService<IDirectoryRightsMapping>(), sp.GetRequiredService<UserGroupService>()));
        services.TryAddSingleton(sp => new RightsSync(sp.GetRequiredService<GrantStore>(), sp.GetRequiredService<UserGroupService>(), sp.GetRequiredService<RightsCopyService>(),
            sp.GetRequiredService<IRightsPersistence>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<Watchpoint.Kernel.Cluster.IWorkOwnership>()));
        services.AddHostedService<RightsRefresher>();
        services.AddSingleton<Watchpoint.Api.Contracts.IApiWriteGate, UnconfirmedRightsGate>();
        services.TryAddSingleton<DriftService>();
        services.TryAddSingleton<IDriftService>(sp => sp.GetRequiredService<DriftService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigApplier, RightsConfigApplier>(sp => new RightsConfigApplier(
            sp.GetRequiredService<GrantStore>(), sp.GetRequiredService<UserGroupService>(), sp.GetRequiredService<IRightsPersistence>(),
            sp.GetRequiredService<EscalationGuard>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<IVersionService>, sp.GetRequiredService<GrantCalendars>(),
            sp.GetRequiredService<RightsSync>(), sp.GetRequiredService<RightsAudit>())));
        services.TryAddSingleton(sp => new GrantCalendars(sp.GetRequiredService<GrantStore>(), sp.GetRequiredService<ICopyDirectory>(), sp.GetService<ICalendarUsage>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICalendarReferenceProvider, GrantCalendars>(sp => sp.GetRequiredService<GrantCalendars>()));
        services.TryAddSingleton(sp => new GrantsObjectType(sp.GetRequiredService<GrantStore>(), sp.GetRequiredService<IPermissionCatalogue>(),
            (key, draft) => sp.GetService<ICalendarUsage>()?.Exists(key, draft) ?? sp.GetRequiredService<IRightsCalendars>().Exists(key),
            id => sp.GetRequiredService<IUserGroupService>().Get(UserGroupId.From(id)).IsSuccess));
        services.TryAddSingleton<UserGroupObjectType>();

        // These replace the fallbacks the API, CMD and CFG (administrators only) register with TryAdd, whichever module comes first.
        services.Replace(ServiceDescriptor.Singleton<IConfigurationAuthorizer, ConfigurationAuthorizer>());
        services.TryAddSingleton<IRegistryWriteAuthorizer, RegistryWriteAuthorizer>();
        services.Replace(ServiceDescriptor.Singleton<IPermissionEvaluator, PermissionEvaluatorAdapter>());
        services.Replace(ServiceDescriptor.Singleton<ICommandAuthorizer, CommandAuthorizer>());
        return services;
    }

    /// <summary>Loads grants and groups from storage and registers the configuration object type; the host calls it after the schema migrations.</summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        await services.GetRequiredService<RightsSync>().ReadAsync(cancellationToken).ConfigureAwait(false);
        _ = services.GetService<CommandPermissionGenerator>();
        Register(services);
        services.GetRequiredService<RightsEvaluator>().WatchSchedules();
        ReportPublishers(services);
    }

    /// <summary>Says at every start how many users besides the administrators can change the configuration: grants give that right since T3.02g.</summary>
    private static void ReportPublishers(IServiceProvider sp)
    {
        var users = sp.GetRequiredService<IRightsUserLookup>();
        var evaluator = sp.GetRequiredService<IRightsEvaluator>();
        var now = sp.GetRequiredService<TimeProvider>().GetUtcNow();
        var publish = PermissionCode.FromTrusted("config.publish");
        var count = sp.GetRequiredService<GrantStore>().All().Count(g => users.Find(g.User) is { Administrator: false } && evaluator.HasPermission(g.User, publish, now));
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Watchpoint.Rights");
        if (count > 0)
        {
            RightsLog.ConfigurationPublishers(logger, count);
        }
    }

    private static void Register(IServiceProvider sp)
    {
        var registry = sp.GetService<IConfigObjectTypeRegistry>();
        if (registry is not null && registry.Find(UserGroupObjectType.TypeName) is null)
        {
            registry.Register(sp.GetRequiredService<UserGroupObjectType>());
        }

        if (registry is not null && registry.Find(GrantsObjectType.TypeName) is null)
        {
            registry.Register(sp.GetRequiredService<GrantsObjectType>());
        }
    }
}
