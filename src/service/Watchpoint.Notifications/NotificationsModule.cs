using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Rosters;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Adapters;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Contracts.Push;
using Watchpoint.Notifications.Internal.Channels.Email;
using Watchpoint.Notifications.Internal.Channels.Push;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Notifications.Internal.Templates;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Notifications;

/// <summary>Registration of the notifications module (spec NOT).</summary>
public static class NotificationsModule
{
    /// <summary>
    /// Registers storage, the router (<see cref="INotificationService"/>), templates, the outbox and its delivery workers, the e-mail and
    /// webhook channels, contacts, subscriptions and verification. Needs identity, rights, storage; uses maintenance, registry, secrets and the
    /// event log when present.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The node configuration (section <c>Notifications</c>); <see langword="null"/> uses the defaults.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointNotifications(this IServiceCollection services, IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddModuleStorage<NotificationsDbContext>(NotificationsDbContext.ModuleName, providers => providers.Add<NotificationsPostgresDbContext>("postgres"));
        var options = services.AddOptions<NotificationsOptions>();
        if (configuration is not null)
        {
            options.Bind(configuration.GetSection(NotificationsOptions.Section));

            // The links lead to the web client's address unless another one is named (spec WEB §7, NOT §6.2).
            if (configuration["Web:PublicUrl"] is { Length: > 0 } url)
            {
                options.PostConfigure(o => o.PublicWebUrl ??= url.Trim().TrimEnd('/') + WebClientOptions.AppPath);
            }
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<NotificationsMetrics>();
        services.TryAddSingleton<NotificationsReady>();
        services.TryAddSingleton<ModelSchemas>();
        services.TryAddSingleton<TemplateValidator>();
        services.TryAddSingleton<DefaultTemplates>();
        services.TryAddSingleton<TemplateCatalog>();
        services.TryAddSingleton<TemplateRenderer>();
        services.TryAddSingleton<Contracts.Templates.ITemplateRenderer>(sp => sp.GetRequiredService<TemplateRenderer>());
        services.TryAddSingleton<NotificationConfigStore>();
        services.TryAddSingleton<OutboxStore>();
        services.TryAddSingleton<INotificationStatistics>(sp => sp.GetRequiredService<OutboxStore>());
        services.TryAddSingleton<OutboxSignal>();
        services.TryAddSingleton<VerifiedAddresses>();
        services.TryAddSingleton(sp => new RecipientResolver(sp.GetRequiredService<IUserDirectory>(), sp.GetService<IUserGroupService>(),
            SiteTimeZone(sp.GetService<IRegistryReader>())));
        services.TryAddSingleton(sp => new RosterDuty(sp.GetRequiredService<NotificationConfigStore>(), sp.GetService<IQuietHoursCalendar>(), SiteTimeZone(sp.GetService<IRegistryReader>())));
        services.TryAddSingleton<IOnCallResolver>(sp => sp.GetRequiredService<RosterDuty>());
        services.TryAddSingleton(sp => new RosterService(sp.GetRequiredService<NotificationConfigStore>(), sp.GetRequiredService<RosterDuty>(), sp.GetRequiredService<RecipientResolver>(),
            sp.GetRequiredService<VerifiedAddresses>(), sp.GetRequiredService<IUserDirectory>(), sp.GetRequiredService<IAuditSink>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ICalendarUsage>(), sp.GetService<IAlarmNotifyActions>()));
        services.TryAddSingleton<IRosterStatus>(sp => sp.GetRequiredService<RosterService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICalendarReferenceProvider, RosterService>(sp => sp.GetRequiredService<RosterService>()));
        services.TryAddSingleton(sp => new RosterCalls(sp.GetRequiredService<OutboxStore>(), sp.GetRequiredService<NotificationRouter>(), sp.GetRequiredService<UnreachedReport>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<RosterCalls>>(), sp.GetService<IAlarmQuery>(), sp.GetRequiredService<NotificationsReady>()));
        services.AddHostedService(sp => sp.GetRequiredService<RosterCalls>());
        services.TryAddSingleton(sp => new SubscriptionMatcher(Ancestors(sp.GetService<IRegistryReader>())));
        services.TryAddSingleton(sp => new AlarmVisibility(sp.GetRequiredService<IRightsEvaluator>()));
        services.TryAddSingleton(sp => new QuietHours(sp.GetService<IQuietHoursCalendar>()));
        services.TryAddSingleton(sp =>
        {
            var users = sp.GetRequiredService<IUserDirectory>();
            var groups = sp.GetService<IUserGroupService>();
            var registry = sp.GetService<IRegistryReader>();
            return new RecipientNames(
                id => users.Get(id).TryGetValue(out var user, out _) ? user.DisplayName : null,
                id => groups?.Get(id).TryGetValue(out var group, out _) == true ? group.Name : null,
                id => registry?.GetLocation(id).TryGetValue(out var own, out _) == true ? [.. registry.GetAncestors(id).Append(own).Select(l => (l.Id, l.Name))] : [],
                sp.GetRequiredService<IRightsEvaluator>(), sp.GetRequiredService<DefaultTemplates>(), sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton(sp => new MessageFactory(sp.GetRequiredService<TemplateCatalog>(), sp.GetRequiredService<Contracts.Templates.ITemplateRenderer>(),
            sp.GetRequiredService<IOptions<NotificationsOptions>>(), SiteName(sp.GetService<IRegistryReader>()), sp.GetRequiredService<RecipientNames>(), sp.GetService<ILogger<MessageFactory>>()));
        services.TryAddSingleton(sp => new NotificationRouter(sp.GetRequiredService<OutboxStore>(), sp.GetRequiredService<NotificationConfigStore>(),
            sp.GetRequiredService<RecipientResolver>(), sp.GetRequiredService<SubscriptionMatcher>(), sp.GetRequiredService<AlarmVisibility>(),
            sp.GetRequiredService<QuietHours>(), sp.GetRequiredService<MessageFactory>(), sp.GetRequiredService<VerifiedAddresses>(),
            sp.GetRequiredService<OutboxSignal>(), sp.GetRequiredService<IRightsEvaluator>(), sp.GetRequiredService<IOptions<NotificationsOptions>>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<NotificationRouter>>(),
            sp.GetRequiredService<UnreachedReport>(), sp.GetService<IMaintenanceStatus>(), sp.GetRequiredService<IOnCallResolver>()));
        services.TryAddSingleton<INotificationService>(sp => sp.GetRequiredService<NotificationRouter>());
        services.TryAddSingleton<INotificationReach>(sp => new NotificationReach(sp.GetRequiredService<RecipientResolver>(), sp.GetRequiredService<NotificationConfigStore>(),
            sp.GetRequiredService<VerifiedAddresses>(), sp.GetRequiredService<OutboxStore>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<IUserGroupService>()));
        services.TryAddSingleton(sp => new RetryPolicy([.. sp.GetRequiredService<IOptions<NotificationsOptions>>().Value.RetryDelays],
            sp.GetRequiredService<IOptions<NotificationsOptions>>().Value.CriticalFallbackAfter));
        services.TryAddSingleton(sp => new AlarmTimeline(sp.GetService<IEventLogWriter>(), sp.GetService<ILogRecordTypeRegistry>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<AlarmTimeline>>()));
        services.AddSystemEvents(UnreachedReport.Definition);
        services.TryAddSingleton(sp => new UnreachedReport(sp.GetRequiredService<AlarmTimeline>(), sp.GetService<ISystemEventPublisher>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<UnreachedReport>>()));
        services.TryAddSingleton<FallbackRouter>();
        services.TryAddSingleton<FinalFailures>();
        services.AddSystemEvents(QuotaGate.Definition);
        services.TryAddSingleton(sp => new QuotaGate(sp.GetRequiredService<IDbContextFactory<NotificationsDbContext>>(), sp.GetRequiredService<NotificationConfigStore>(),
            sp.GetRequiredService<IOptions<NotificationsOptions>>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<QuotaGate>>(), sp.GetService<ISystemEventPublisher>()));
        services.TryAddSingleton<INotificationQuotaStatus>(sp => sp.GetRequiredService<QuotaGate>());
        services.TryAddSingleton<FloodSummaries>();
        services.AddSystemEvents(ModemDesk.Definition);
        services.TryAddSingleton(sp => new ModemNode(sp.GetService<SystemInfo>()?.NodeName, sp.GetService<SystemInfo>()?.NodeId));
        services.TryAddSingleton(sp => new ModemDesk(sp.GetRequiredService<IDbContextFactory<NotificationsDbContext>>(), sp.GetRequiredService<NotificationConfigStore>(),
            sp.GetRequiredService<ChannelRegistry>(), sp.GetRequiredService<QuotaGate>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<ModemDesk>>(),
            sp.GetRequiredService<ModemNode>(), sp.GetService<ISystemEventPublisher>()));
        services.TryAddSingleton<IModemStatus>(sp => sp.GetRequiredService<ModemDesk>());
        services.TryAddSingleton(sp => new RelayClient(sp.GetRequiredService<IOptions<NotificationsOptions>>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<IPushRelaySigner>()));
        services.TryAddSingleton<PushSite>();
        services.TryAddSingleton(sp => new PushPhones(sp.GetRequiredService<IDbContextFactory<NotificationsDbContext>>(), sp.GetRequiredService<PushSite>(), sp.GetRequiredService<IUserDirectory>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetService<ISecretVault>()));
        services.TryAddSingleton<IPushPhones>(sp => sp.GetRequiredService<PushPhones>());
        services.TryAddSingleton(sp => new PushSender(sp.GetRequiredService<IDbContextFactory<NotificationsDbContext>>(), sp.GetRequiredService<PushSite>(), sp.GetRequiredService<PushPhones>(),
            sp.GetRequiredService<OutboxStore>(), sp.GetRequiredService<AlarmTimeline>(), SiteName(sp.GetService<IRegistryReader>()),
            sp.GetRequiredService<QuietHours>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<IAlarmQuery>()));
        services.TryAddSingleton<IPushStatus, PushStatus>();
        services.TryAddSingleton<PushKeeper>();
        services.AddHostedService(sp => sp.GetRequiredService<PushKeeper>());
        services.TryAddSingleton<DeliveryWorker>();
        services.TryAddSingleton<ChannelRegistry>();
        services.TryAddSingleton<ContactVerification>();
        services.AddHttpClient();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChannelFactory, EmailChannelFactory>(sp => new EmailChannelFactory(
            () => new MailKitSmtpSession(), () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("notifications.oauth"),
            sp.GetRequiredService<IOptions<NotificationsOptions>>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<ISecretVault>(), sp.GetService<IAttachmentSource>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChannelFactory, WebhookChannelFactory>(sp => new WebhookChannelFactory(
            sp.GetRequiredService<TimeProvider>(), sp.GetService<ISecretVault>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChannelFactory, SmsChannelFactory>(sp => new SmsChannelFactory(
            sp.GetRequiredService<ModemDesk>, sp.GetRequiredService<TimeProvider>(), sp.GetService<ISecretVault>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChannelFactory, PushChannelFactory>());
        services.TryAddSingleton<NotificationAdmin>();
        services.TryAddSingleton(sp => new DeliveryReports(sp.GetRequiredService<OutboxStore>(), sp.GetRequiredService<NotificationConfigStore>(), sp.GetRequiredService<AlarmTimeline>(),
            sp.GetRequiredService<FallbackRouter>(), sp.GetRequiredService<FinalFailures>(), sp.GetRequiredService<IOptions<NotificationsOptions>>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<DeliveryReports>>(), sp.GetService<ISecretVault>()));
        services.TryAddSingleton<ContactService>();
        services.TryAddSingleton<Contracts.Contacts.IExternalContacts>(sp => sp.GetRequiredService<ContactService>());
        services.TryAddSingleton<SubscriptionService>();
        services.TryAddSingleton(sp => new QuietCalendars(sp.GetRequiredService<NotificationConfigStore>(), sp.GetRequiredService<IUserDirectory>(), sp.GetService<ICalendarUsage>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICalendarReferenceProvider, QuietCalendars>(sp => sp.GetRequiredService<QuietCalendars>()));
        services.TryAddSingleton(sp => new ChannelSecrets(sp.GetService<ISecretVault>()));
        services.TryAddSingleton<ChannelValidator>(sp => new ChannelValidator(sp.GetService<ISecretVault>()));
        services.TryAddSingleton(sp => new AlarmModel(sp.GetService<IRegistryReader>()));
        services.TryAddSingleton(sp => new TemplateService(sp.GetRequiredService<NotificationConfigStore>(), sp.GetRequiredService<Contracts.Templates.ITemplateRenderer>(),
            sp.GetRequiredService<MessageFactory>(), sp.GetRequiredService<AlarmModel>(), sp.GetService<IAlarmQuery>()));
        services.TryAddSingleton(sp => new RetentionPurger(sp.GetRequiredService<OutboxStore>(), sp.GetRequiredService<IOptions<NotificationsOptions>>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<RetentionPurger>>(), sp.GetRequiredService<NotificationsReady>()));
        services.AddHostedService(sp => sp.GetRequiredService<RetentionPurger>());
        services.AddHostedService<ModemWatch>(); // After the delivery at the stop: it gives the modems back.
        services.AddSingleton<DeliveryService>();
        services.AddHostedService(sp => sp.GetRequiredService<DeliveryService>());
        services.AddSingleton<IOutsideWork>(sp => sp.GetRequiredService<DeliveryService>());

        // ALM hook (replaces ALM's logging default).
        services.TryAddSingleton(sp => new AlarmNotificationHook(sp.GetRequiredService<INotificationService>(), sp.GetRequiredService<AlarmModel>(),
            sp.GetRequiredService<OutboxStore>(), sp.GetRequiredService<UnreachedReport>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<NotificationsReady>(), sp.GetService<IMaintenanceStatus>()));
        services.Replace(ServiceDescriptor.Singleton<IAlarmNotificationHook>(sp => sp.GetRequiredService<AlarmNotificationHook>()));

        // System events (maintenance, health, quota, modem): decorates EVT's publisher when it is registered.
        var events = services.AddOptions<SystemEventOptions>();
        if (configuration is not null)
        {
            events.Bind(configuration.GetSection(SystemEventOptions.Section));
        }

        services.TryAddSingleton(sp => new SystemEventNotifier(sp.GetRequiredService<INotificationService>(), sp.GetRequiredService<IOptions<SystemEventOptions>>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<SystemEventNotifier>>(), sp.GetService<ISystemEventCatalogue>(), sp.GetService<IMaintenanceStatus>()));
        Decorate<ISystemEventPublisher>(services, (sp, inner) => new NotifyingSystemEventPublisher(inner, () => sp.GetRequiredService<SystemEventNotifier>()));
        Decorate<IScriptEvents>(services, (sp, inner) => new NotifyingScriptEvents(inner, () => sp.GetRequiredService<SystemEventNotifier>()));

        // CFG object types and applier.
        services.TryAddSingleton<ChannelObjectType>();
        services.TryAddSingleton(sp => new TemplateObjectType(sp.GetRequiredService<NotificationConfigStore>(), sp.GetRequiredService<Contracts.Templates.ITemplateRenderer>()));
        services.TryAddSingleton<ContactObjectType>();
        services.TryAddSingleton<RosterObjectType>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigApplier, NotificationConfigApplier>(sp => new NotificationConfigApplier(
            [sp.GetRequiredService<ChannelObjectType>(), sp.GetRequiredService<TemplateObjectType>(), sp.GetRequiredService<ContactObjectType>(),
                sp.GetRequiredService<RosterObjectType>()],
            sp.GetRequiredService<IDbContextFactory<NotificationsDbContext>>(), sp.GetRequiredService<NotificationConfigStore>(), sp.GetRequiredService<RosterService>(),
            sp.GetService<ICalendarUsage>())));

        // One cache for both parts: the settings of the users are apart so that a publish does not make a user wait.
        services.AddConfigurationPart(ConfigurationParts.Notifications, (sp, ct) => sp.GetRequiredService<NotificationConfigStore>().ReloadAsync(ct));
        services.AddConfigurationPart(ConfigurationParts.NotificationSettings, (sp, ct) => sp.GetRequiredService<NotificationConfigStore>().ReloadAsync(ct));
        return services;
    }

    /// <summary>Registers the alarm timeline record kind and loads the configuration; the host calls it after the schema migrations.</summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetService<ILogRecordTypeRegistry>()?.Register(HistoryRecordKinds.AlarmNotificationStatus, 1, NotificationsJson.Default.AlarmNotificationStatusBody);
        if (services.GetService<IConfigObjectTypeRegistry>() is { } registry)
        {
            registry.Register(services.GetRequiredService<ChannelObjectType>());
            registry.Register(services.GetRequiredService<TemplateObjectType>());
            registry.Register(services.GetRequiredService<ContactObjectType>());
            registry.Register(services.GetRequiredService<RosterObjectType>());
        }

        services.GetRequiredService<SystemEventNotifier>().Start();
        await services.GetRequiredService<NotificationConfigStore>().LoadAsync(cancellationToken).ConfigureAwait(false);
        services.GetRequiredService<NotificationsReady>().Set();
    }

    /// <summary>Wraps the last registration of a service (when there is one) with a decorator.</summary>
    private static void Decorate<TService>(IServiceCollection services, Func<IServiceProvider, TService, TService> decorate)
        where TService : class
    {
        var index = -1;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(TService) && !services[i].IsKeyedService)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return;
        }

        var inner = services[index];
        services[index] = ServiceDescriptor.Describe(typeof(TService), sp => decorate(sp, Resolve(sp, inner)), inner.Lifetime);

        static TService Resolve(IServiceProvider sp, ServiceDescriptor descriptor) => descriptor switch
        {
            { ImplementationInstance: TService instance } => instance,
            { ImplementationFactory: { } factory } => (TService)factory(sp),
            { ImplementationType: { } type } => (TService)ActivatorUtilities.CreateInstance(sp, type),
            _ => throw new InvalidOperationException("Unsupported registration of " + typeof(TService).Name),
        };
    }

    /// <summary>The site's time zone, read when a message is routed (the registry loads its snapshot from the database at first use).</summary>
    private static Func<string> SiteTimeZone(IRegistryReader? registry) => () => registry?.Site.DefaultTimezone ?? "UTC";

    private static Func<string> SiteName(IRegistryReader? registry) => () => registry?.Site.Name.Default ?? "Watchpoint";

    private static Func<LocationId, IEnumerable<LocationId>> Ancestors(IRegistryReader? registry) =>
        location => registry is null ? [location] : new[] { location }.Concat(registry.GetAncestors(location).Select(l => l.Id));
}
