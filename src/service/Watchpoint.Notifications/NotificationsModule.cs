using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Rosters;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Channels.Email;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Notifications.Internal.Templates;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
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
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<NotificationsMetrics>();
        services.TryAddSingleton<ModelSchemas>();
        services.TryAddSingleton<TemplateValidator>();
        services.TryAddSingleton<DefaultTemplates>();
        services.TryAddSingleton<TemplateCatalog>();
        services.TryAddSingleton<TemplateRenderer>();
        services.TryAddSingleton<Contracts.Templates.ITemplateRenderer>(sp => sp.GetRequiredService<TemplateRenderer>());
        services.TryAddSingleton<NotificationConfigStore>();
        services.TryAddSingleton<OutboxStore>();
        services.TryAddSingleton<OutboxSignal>();
        services.TryAddSingleton<VerifiedAddresses>();
        services.TryAddSingleton(sp => new RecipientResolver(sp.GetRequiredService<IUserDirectory>(), sp.GetService<IUserGroupService>(),
            sp.GetService<IOnCallResolver>(), SiteTimeZone(sp)));
        services.TryAddSingleton(sp => new SubscriptionMatcher(Ancestors(sp.GetService<IRegistryReader>())));
        services.TryAddSingleton(sp => new AlarmVisibility(sp.GetRequiredService<IRightsEvaluator>(), sp.GetService<Alarms.Contracts.IAlarmViewerDirectory>()));
        services.TryAddSingleton(sp => new QuietHours(sp.GetService<IQuietHoursCalendar>()));
        services.TryAddSingleton(sp => new MessageFactory(sp.GetRequiredService<TemplateCatalog>(), sp.GetRequiredService<Contracts.Templates.ITemplateRenderer>(),
            sp.GetRequiredService<IOptions<NotificationsOptions>>(), SiteName(sp.GetService<IRegistryReader>())));
        services.TryAddSingleton(sp => new NotificationRouter(sp.GetRequiredService<OutboxStore>(), sp.GetRequiredService<NotificationConfigStore>(),
            sp.GetRequiredService<RecipientResolver>(), sp.GetRequiredService<SubscriptionMatcher>(), sp.GetRequiredService<AlarmVisibility>(),
            sp.GetRequiredService<QuietHours>(), sp.GetRequiredService<MessageFactory>(), sp.GetRequiredService<VerifiedAddresses>(),
            sp.GetRequiredService<OutboxSignal>(), sp.GetRequiredService<IRightsEvaluator>(), sp.GetRequiredService<IOptions<NotificationsOptions>>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<NotificationRouter>>(), sp.GetService<IMaintenanceStatus>()));
        services.TryAddSingleton<INotificationService>(sp => sp.GetRequiredService<NotificationRouter>());
        services.TryAddSingleton(sp => new RetryPolicy([.. sp.GetRequiredService<IOptions<NotificationsOptions>>().Value.RetryDelays],
            sp.GetRequiredService<IOptions<NotificationsOptions>>().Value.CriticalFallbackAfter));
        services.TryAddSingleton(sp => new AlarmTimeline(sp.GetService<IEventLogWriter>(), sp.GetService<ILogRecordTypeRegistry>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<AlarmTimeline>>()));
        services.TryAddSingleton<FallbackRouter>();
        services.TryAddSingleton<DeliveryWorker>();
        services.TryAddSingleton<ChannelRegistry>();
        services.TryAddSingleton<ContactVerification>();
        services.AddHttpClient();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChannelFactory, EmailChannelFactory>(sp => new EmailChannelFactory(
            () => new MailKitSmtpSession(), () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("notifications.oauth"),
            sp.GetRequiredService<IOptions<NotificationsOptions>>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<ISecretVault>(), sp.GetService<IAttachmentSource>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChannelFactory, WebhookChannelFactory>(sp => new WebhookChannelFactory(
            sp.GetRequiredService<TimeProvider>(), sp.GetService<ISecretVault>())));
        services.AddHostedService<DeliveryService>();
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
        await services.GetRequiredService<NotificationConfigStore>().LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string SiteTimeZone(IServiceProvider services) =>
        services.GetService<IRegistryReader>() is { } registry ? registry.Site.DefaultTimezone : "UTC";

    private static Func<string> SiteName(IRegistryReader? registry) => () => registry?.Site.Name.Default ?? "Watchpoint";

    private static Func<LocationId, IEnumerable<LocationId>> Ancestors(IRegistryReader? registry) =>
        location => registry is null ? [location] : new[] { location }.Concat(registry.GetAncestors(location).Select(l => l.Id));
}
