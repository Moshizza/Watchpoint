using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Configuration.Internal;
using Watchpoint.Configuration.Internal.Api;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Configuration.Internal.ImportExport;
using Watchpoint.Configuration.Internal.Locks;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Configuration.Internal.Storage;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Configuration.Internal.Versions;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Configuration;

/// <summary>Service registration of the configuration module (spec CFG §3).</summary>
public static class ConfigurationModule
{
    /// <summary>
    /// Adds the object type registry, the draft service, the quick edit, soft locks (in memory until <see cref="AddConfigurationPublishing"/>)
    /// and import/export. The host provides the ports: <see cref="IConfigurationAuthorizer"/>
    /// (RGT), <see cref="IApprovalPolicy"/> (settings), <see cref="IDraftRepository"/> (an in-memory one unless <see cref="AddConfigurationPublishing"/>
    /// stores drafts in <c>wp_config</c>), and optionally <see cref="ILicenceProjection"/> (LIC). Secrets of drafts go to <c>ISecretVault</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="settings">The settings, or <see langword="null"/> for the defaults.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddWatchpointConfiguration(this IServiceCollection services, ConfigurationSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(settings ?? new ConfigurationSettings());
        services.TryAddSingleton<DraftFiles>();
        services.TryAddSingleton<IDraftRepository, InMemoryDraftRepository>();
        services.TryAddSingleton<IApprovalPolicy>(sp => new SettingsApprovalPolicy(sp.GetRequiredService<ConfigurationSettings>()));
        services.AddSingleton<ObjectTypeRegistry>();
        services.AddSingleton<IConfigObjectTypeRegistry>(sp => sp.GetRequiredService<ObjectTypeRegistry>());
        services.AddSingleton<DraftSecrets>();
        services.AddSingleton(sp => new DraftValidator(sp.GetRequiredService<IConfigObjectTypeRegistry>(), sp.GetService<ILicenceProjection>()));
        services.TryAddSingleton<ISoftLockStore, InMemorySoftLockStore>();
        services.AddSingleton<ILockService>(sp => new SoftLockService(
            sp.GetRequiredService<ISoftLockStore>(), sp.GetRequiredService<IConfigObjectTypeRegistry>(), sp.GetRequiredService<IConfigurationAuthorizer>(),
            sp.GetRequiredService<ConfigurationSettings>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<ISoftLockNotifier>(),
            sp.GetService<ILogger<SoftLockService>>(), sp.GetService<IConfigAudit>()));
        services.AddSingleton<DraftService>();
        services.AddSingleton<IImportExportService>(sp => new ImportExportService(
            sp.GetRequiredService<DraftService>(), sp.GetRequiredService<IConfigObjectTypeRegistry>(), sp.GetRequiredService<IConfigurationAuthorizer>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetService<ILogger<ImportExportService>>(), sp.GetService<IConfigAudit>(),
            sp.GetService<IFileStore>(), sp.GetService<IFileTransfer>()));
        services.AddSingleton<IFileAccessPolicy, BundleUploadPolicy>();
        services.AddSingleton<IDraftService>(sp => sp.GetRequiredService<DraftService>());
        services.TryAddSingleton<IConfigObjectNames>(sp => new ConfigObjectNames(
            sp.GetRequiredService<IConfigObjectTypeRegistry>(), sp.GetRequiredService<IConfigurationAuthorizer>(), sp.GetService<IPublishStore>()));
        services.AddSingleton<IQuickEdit>(sp => new QuickEdit(
            sp.GetRequiredService<DraftService>(),
            sp.GetRequiredService<IConfigObjectTypeRegistry>(),
            sp.GetRequiredService<IConfigurationAuthorizer>(),
            sp.GetRequiredService<IApprovalPolicy>(),
            sp.GetService<IPublishService>(),
            sp.GetRequiredService<ILogger<QuickEdit>>(),
            sp.GetService<IConfigAudit>()));
        return services;
    }

    /// <summary>Registers the file category of an uploaded configuration bundle (FIL §4).</summary>
    /// <param name="services">The service provider, with the file store.</param>
    public static void RegisterFileCategories(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<IFileCategories>().Register(new FileCategory(BundlePackage.Category, DraftFiles.OwnerModule, BundlePackage.MaxBytes,
            new HashSet<string>(StringComparer.Ordinal) { "application/zip" }, DefaultRetention: TimeSpan.FromDays(1), QuotaBytes: 5 * BundlePackage.MaxBytes));
    }

    /// <summary>
    /// Adds publishing (spec CFG §7–§8) on PostgreSQL: drafts and versions in <c>wp_config</c> (replacing the in-memory draft
    /// repository), the publish orchestrator (<see cref="IPublishService"/>), <see cref="IDraftPublisher"/> (approval, scheduled
    /// publish when the host registers an <see cref="IConfigScheduler"/>, rebase), <see cref="IVersionService"/>, <c>config.published</c> on <c>WP_CFG</c>,
    /// the appliers of the registry, the integrations and (when IDN is registered before) the users and providers, and the M2 fallback <see cref="IConfigurationAuthorizer"/> (administrators) unless
    /// RGT registered one. Call after <see cref="AddWatchpointConfiguration"/>; needs STO, PIP, REG and IDN.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddConfigurationPublishing(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddModuleStorage<ConfigDbContext>(ConfigDbContext.ModuleName, p => p.Add<ConfigPostgresDbContext>("postgres"));
        services.Replace(ServiceDescriptor.Singleton<IDraftRepository, PostgresDraftRepository>());
        services.Replace(ServiceDescriptor.Singleton<ISoftLockStore, PostgresSoftLockStore>());
        services.TryAddSingleton<IConfigurationAuthorizer, FallbackConfigurationAuthorizer>();
        services.TryAddSingleton<IPublishStore, PostgresPublishStore>();
        services.TryAddSingleton<IConfigPublishedSink, LogConfigPublishedSink>();
        services.AddLoggingAuditSink(); // AUD replaces it
        services.TryAddSingleton<IConfigAudit>(sp => new ConfigAuditTrail(sp.GetRequiredService<IAuditSink>(), sp.GetService<IUserDirectory>()));
        services.AddSingleton<IConfigApplier, RegistryConfigApplier>();
        services.AddSingleton<RegistryConfigSource>();
        services.AddSingleton<DiscoveredDeviceRules>();
        services.AddSingleton<DiscoveredToDraft>();
        services.AddSingleton<IConfigApplier, IntegrationsConfigApplier>();
        // A package upgrade writes a connection outside publishing: it must not go around the four-eyes rule.
        services.AddSingleton<Integrations.Contracts.IUpgradePolicy, UpgradePolicy>();
        services.AddSingleton<Integrations.Contracts.IConnectionUses, ConnectionUsesFinder>();
        services.AddSingleton<IntegrationsConfigSource>();
        if (services.Any(d => d.ServiceType == typeof(IIdentityConfiguration)))
        {
            services.AddSingleton<IdentityConfigDocuments>();
            services.AddSingleton<IConfigModuleDocuments>(sp => sp.GetRequiredService<IdentityConfigDocuments>());
            services.AddSingleton<IConfigApplier>(sp => new IdentityConfigApplier(
                sp.GetRequiredService<IIdentityConfiguration>(), sp.GetRequiredService<IdentityConfigDocuments>(), sp.GetService<Watchpoint.Secrets.Contracts.ISecretVault>()));
        }

        services.AddSingleton<Watchpoint.Registry.Contracts.IRegistryQuickEditRouter>(sp => new RegistryQuickEditRouter(
            sp.GetRequiredService<Watchpoint.Registry.Contracts.IRegistryReader>(), sp.GetRequiredService<IQuickEdit>(), sp.GetRequiredService<IConfigObjectTypeRegistry>(),
            sp.GetRequiredService<IConfigurationAuthorizer>(), sp.GetRequiredService<IApprovalPolicy>(), sp.GetRequiredService<ILogger<RegistryQuickEditRouter>>(), sp.GetService<IConfigAudit>()));
        services.TryAddSingleton(sp => new PublishOrchestrator(
            sp.GetRequiredService<IDraftRepository>(), sp.GetRequiredService<DraftService>(), sp.GetRequiredService<IConfigObjectTypeRegistry>(),
            sp.GetServices<IConfigApplier>(), sp.GetRequiredService<IPublishStore>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PublishOrchestrator>>(), sp.GetService<IConfigPublishedSink>(), sp.GetService<IConfigAudit>(), sp.GetService<IMeterFactory>(),
            sp.GetService<IConfigurationRevisions>()));
        services.TryAddSingleton<IPublishService>(sp => sp.GetRequiredService<PublishOrchestrator>());
        services.TryAddSingleton(sp => new DraftPublisher(
            sp.GetRequiredService<DraftService>(), sp.GetRequiredService<IDraftRepository>(), sp.GetRequiredService<IPublishService>(),
            sp.GetRequiredService<IConfigObjectTypeRegistry>(), sp.GetRequiredService<IConfigurationAuthorizer>(), sp.GetRequiredService<IApprovalPolicy>(),
            sp.GetRequiredService<IPublishStore>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<DraftPublisher>>(),
            sp.GetService<IConfigScheduler>(), sp.GetService<IConfigAudit>(), sp.GetService<IAuthenticationService>() is { } sessions ? new Adapters.IdentityPublishStepUp(sessions) : null,
            sp.GetService<IConfigNotices>()));
        services.TryAddSingleton<IDraftPublisher>(sp => sp.GetRequiredService<DraftPublisher>());
        services.TryAddSingleton<PublishRecovery>();
        services.TryAddSingleton<PublishRecoveryService>();
        services.AddHostedService(sp => sp.GetRequiredService<PublishRecoveryService>());
        services.TryAddSingleton<IVersionService, VersionService>();
        return services;
    }

    /// <summary>
    /// Adds what the configuration REST API needs besides the services (T3.02d): the <c>drafts</c> live topic and the feed of
    /// draft changes behind it (a decorator of the registered <see cref="IDraftRepository"/>). Call after
    /// <see cref="AddConfigurationPublishing"/> (or <see cref="AddWatchpointConfiguration"/>) and with the API's live hub; map the
    /// endpoints with <see cref="ConfigurationEndpoints.MapConfigurationEndpoints"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddConfigurationApi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var inner = services.LastOrDefault(d => d.ServiceType == typeof(IDraftRepository))
            ?? throw new InvalidOperationException("AddWatchpointConfiguration must be called before AddConfigurationApi.");
        services.AddSingleton<DraftChangeFeed>();
        services.Replace(ServiceDescriptor.Singleton<IDraftRepository>(sp => new NotifyingDraftRepository(Create(sp, inner), sp.GetRequiredService<DraftChangeFeed>())));
        services.AddLiveTopic<DraftsTopic>();
        return services;

        static IDraftRepository Create(IServiceProvider sp, ServiceDescriptor descriptor) => descriptor switch
        {
            { ImplementationInstance: IDraftRepository instance } => instance,
            { ImplementationFactory: { } factory } => (IDraftRepository)factory(sp),
            { ImplementationType: { } type } => (IDraftRepository)ActivatorUtilities.CreateInstance(sp, type),
            _ => throw new InvalidOperationException("Unsupported IDraftRepository registration."),
        };
    }

    /// <summary>
    /// Registers the object types of the modules that can publish (CFG §4), in catalogue order: REG and IRT, and the described types of every
    /// module that brings its documents (<see cref="IConfigModuleDocuments"/>). ALM and RGT register their types themselves.
    /// </summary>
    /// <param name="provider">The services.</param>
    public static void RegisterPublishableTypes(IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var registry = provider.GetRequiredService<IConfigObjectTypeRegistry>();
        var modules = provider.GetServices<IConfigModuleDocuments>().ToDictionary(m => m.Module, StringComparer.Ordinal);
        var fieldRules = new RegistryFieldRules(provider.GetRequiredService<Watchpoint.Registry.Contracts.IRegistryReader>());
        var imports = provider.GetRequiredService<DiscoveredDeviceRules>();
        var connections = new ConnectionRules(provider.GetRequiredService<Watchpoint.Registry.Contracts.IRegistryReader>());
        var devicesOfScripts = new ScriptDeviceRules(provider.GetRequiredService<Watchpoint.Registry.Contracts.IRegistryReader>(), registry);
        async ValueTask<IReadOnlyList<Problem>> RegistryRule(DraftEntry entry, IDraftView draft, CancellationToken ct) =>
            [.. await fieldRules.ValidateAsync(entry, draft, ct).ConfigureAwait(false), .. await imports.ValidateAsync(entry, draft, ct).ConfigureAwait(false)];
        foreach (var definition in ModuleObjectTypes.All.Where(d => registry.Find(d.Type) is null))
        {
            if (modules.TryGetValue(definition.Module, out var documents))
            {
                Func<DraftEntry, IDraftView, CancellationToken, ValueTask<IReadOnlyList<Problem>>> rule = definition.Type != ScriptDeviceRules.Type ? documents.ValidateAsync
                    : async (entry, draft, ct) => [.. await documents.ValidateAsync(entry, draft, ct).ConfigureAwait(false), .. await devicesOfScripts.ValidateAsync(entry, draft, ct).ConfigureAwait(false)];
                registry.Register(new DocumentObjectType(definition with { Rule = rule, DraftRule = documents.ValidateDraftAsync, StepUp = documents.RequiresStepUpAsync }, documents));
            }
            else if (definition.Module is "Registry" or "Integrations")
            {
                IConfigDocumentSource source = definition.Module == "Registry"
                    ? provider.GetRequiredService<RegistryConfigSource>()
                    : provider.GetRequiredService<IntegrationsConfigSource>();
                registry.Register(new DocumentObjectType(definition with { Rule = definition.Module == "Registry" ? RegistryRule : connections.ValidateAsync }, source));
            }
        }
    }

    /// <summary>Re-arms the schedules of scheduled drafts (start-up, phase Runtime).</summary>
    /// <param name="provider">The services.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task.</returns>
    public static Task ResumeScheduledPublishesAsync(IServiceProvider provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.GetRequiredService<DraftPublisher>().ResumeSchedulesAsync(ct);
    }

    /// <summary>Lets the node settle interrupted publishes, now and every minute (start-up, phase Runtime: the modules are loaded).</summary>
    /// <param name="provider">The services.</param>
    public static void StartPublishRecovery(IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        provider.GetRequiredService<PublishRecoveryService>().Start();
    }

    private sealed class UpgradePolicy(ConfigurationSettings settings, IConfigurationAuthorizer authorizer, IUserDirectory? users = null) : Integrations.Contracts.IUpgradePolicy
    {
        private static readonly string[] _start = ["config.integrations.edit", "config.publish"];
        private static readonly string[] _approve = ["config.approve"];
        private static readonly string[] _view = ["config.integrations.view"];

        public string? NameOf(Kernel.Ids.UserId user) => users is not null && users.Get(user).TryGetValue(out var found, out _) ? found.DisplayName : null;

        public bool RequiresApproval => new SettingsApprovalPolicy(settings).RequiresApproval([IntegrationsDocuments.ConnectionType]);

        public async ValueTask<bool> IsAllowedAsync(Kernel.Ids.UserId user, Kernel.Ids.ConnectionId connection, Integrations.Contracts.UpgradeRight right, CancellationToken ct)
        {
            var scope = new ConfigObjectRef(IntegrationsDocuments.ConnectionType, connection.Value);
            var codes = right switch
            {
                Integrations.Contracts.UpgradeRight.Start => _start,
                Integrations.Contracts.UpgradeRight.Approve => _approve,
                _ => _view,
            };
            foreach (var code in codes)
            {
                if (!await authorizer.IsAllowedAsync(user, Kernel.Ids.PermissionCode.FromTrusted(code), scope, ct).ConfigureAwait(false))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private sealed class SettingsApprovalPolicy(ConfigurationSettings settings) : IApprovalPolicy
    {
        public bool RequiresApproval(IReadOnlyCollection<string> objectTypes) => objectTypes.Any(t => settings.ApprovalRequiredFor.Contains(t, StringComparer.Ordinal));
    }
}
