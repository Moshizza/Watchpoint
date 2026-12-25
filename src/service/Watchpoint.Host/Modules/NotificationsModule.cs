using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Files.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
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
        services.TryAddSingleton<IAttachmentSource>(sp => new StoredAttachments(sp.GetRequiredService<IFileStore>()));
        services.AddWatchpointNotifications(context.Configuration);
        services.AddStartupTask<NotificationsStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapNotificationsEndpoints();

    /// <summary>Attachments from FIL. Who asks for the message has checked that its recipient may have the file.</summary>
    private sealed class StoredAttachments(IFileStore files) : IAttachmentSource
    {
        public async Task<AttachmentContent?> ReadAsync(FileId file, CancellationToken ct)
        {
            if (!(await files.OpenAsync(file, null, ct).ConfigureAwait(false)).TryGetValue(out var content, out var error))
            {
                // Gone for good, or tried again later.
                return error.Kind == ErrorKind.NotFound ? null : throw new IOException(error.Code.Value);
            }

            await using (content.ConfigureAwait(false))
            {
                using var memory = new MemoryStream();
                await content.Stream.CopyToAsync(memory, ct).ConfigureAwait(false);
                return new AttachmentContent(content.Info.Name, content.Info.ContentType, memory.ToArray());
            }
        }
    }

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
