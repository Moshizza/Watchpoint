using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Hosting;
using Watchpoint.Notifications;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Scheduling;

namespace Watchpoint.Host.Modules;

/// <summary>Notifications module (spec NOT, HST §5.2): router, templates, outbox, e-mail and webhook channels, subscriptions.</summary>
public sealed class NotificationsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Notifications";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        // Quiet hours follow SCH calendars when the scheduling module is composed; without it no calendar is ever active.
        services.TryAddSingleton<IQuietHoursCalendar>(sp => new SchedulingQuietHours(sp.GetService<ICalendarService>()));
        services.AddWatchpointNotifications(context.Configuration);
        services.AddStartupTask<NotificationsStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapNotificationsEndpoints();

    /// <summary>Quiet hours from SCH calendars.</summary>
    private sealed class SchedulingQuietHours(ICalendarService? calendars) : IQuietHoursCalendar
    {
        public bool IsActive(string calendarKey, DateTimeOffset instant) => calendars?.IsActive(calendarKey, instant) ?? false;

        public DateTimeOffset? NextTransition(string calendarKey, DateTimeOffset after) => calendars?.NextTransition(calendarKey, after);
    }

    /// <summary>Phase <c>Configuration</c>: registers the object types and record kind, loads the configuration after the migrations.</summary>
    private sealed class NotificationsStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Notifications: register object types and load configuration";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Notifications.NotificationsModule.LoadAsync(services, ct);
    }
}
