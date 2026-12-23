using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Notifications.Internal.Contacts;

/// <summary>The calendars of quiet hours (SCH §7), in subscriptions and in the users' own settings; both are named by the user. Those of deleted accounts do not count.</summary>
/// <param name="store">The subscriptions and settings.</param>
/// <param name="users">The users.</param>
/// <param name="usage">The guard against a calendar that is deleted meanwhile; <see langword="null"/> without scheduling.</param>
internal sealed class QuietCalendars(NotificationConfigStore store, IUserDirectory users, ICalendarUsage? usage) : ICalendarReferenceProvider
{
    /// <summary>The kind of a subscription.</summary>
    public const string SubscriptionKind = "notifications.subscription";

    /// <summary>The kind of a user's notification settings.</summary>
    public const string SettingsKind = "notifications.userSettings";

    private const string View = "config.notifications.view";

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<CalendarReference>> GetReferencesAsync(CancellationToken ct)
    {
        var stored = await store.GetAsync(ct).ConfigureAwait(false);
        List<CalendarReference> uses = [];
        foreach (var subscription in stored.Subscriptions)
        {
            Add(uses, subscription.QuietCalendar, SubscriptionKind, subscription.Id.Value, subscription.User);
        }

        foreach (var (user, settings) in stored.UserSettings)
        {
            Add(uses, settings.QuietCalendar, SettingsKind, user.Value, user);
        }

        return uses;
    }

    /// <summary>Announces that quiet hours are being saved: their calendar is not deleted until the lease is disposed.</summary>
    /// <param name="calendar">The calendar key, if any.</param>
    /// <returns>The lease, or a validation error at <c>/quietCalendar</c>.</returns>
    public Result<IDisposable> Use(string? calendar)
    {
        if (string.IsNullOrEmpty(calendar) || usage is null)
        {
            return new NoLease();
        }

        return usage.Begin([calendar], []).TryGetValue(out var lease, out _)
            ? Result.Success(lease)
            : CommonErrors.ValidationFailed([FieldError.Create("/quietCalendar", ErrorCode.FromTrusted(NotificationErrors.CalendarUnknown), ("calendar", calendar))]);
    }

    private void Add(List<CalendarReference> uses, string? calendar, string kind, Guid id, UserId owner)
    {
        if (!string.IsNullOrEmpty(calendar) && users.Get(owner).TryGetValue(out var user, out _))
        {
            uses.Add(new CalendarReference(calendar, kind, id, user.DisplayName, View));
        }
    }

    private sealed class NoLease : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
