using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Notifications.Internal.Contacts;

/// <summary>The calendars of quiet hours (SCH §7), in subscriptions and in the users' own settings; both are named by the user. Those of deleted accounts do not count.
/// Only the user can change them, so they do not keep a calendar from being deleted.</summary>
/// <param name="store">The subscriptions and settings.</param>
/// <param name="users">The users.</param>
/// <param name="usage">The calendars that exist; <see langword="null"/> without scheduling.</param>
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

    /// <summary>
    /// The refusal of a calendar that does not exist. Without a lease: these settings do not keep a calendar from being deleted, before or after they are saved.
    /// </summary>
    /// <param name="calendar">The calendar key, if any.</param>
    /// <returns>A validation error at <c>/quietCalendar</c>, or <see langword="null"/>.</returns>
    public Error? Refusal(string? calendar) => IsMissing(calendar)
        ? CommonErrors.ValidationFailed([FieldError.Create("/quietCalendar", ErrorCode.FromTrusted(NotificationErrors.CalendarUnknown), ("calendar", calendar))])
        : null;

    /// <summary>Whether quiet hours name a calendar that does not exist: they count as none, and the user is told.</summary>
    /// <param name="calendar">The calendar key, if any.</param>
    /// <returns><see langword="true"/> when it is missing.</returns>
    public bool IsMissing(string? calendar) => !string.IsNullOrEmpty(calendar) && usage?.Exists(calendar, []) == false;

    private void Add(List<CalendarReference> uses, string? calendar, string kind, Guid id, UserId owner)
    {
        if (!string.IsNullOrEmpty(calendar) && users.Get(owner).TryGetValue(out var user, out _))
        {
            uses.Add(new CalendarReference(calendar, kind, id, user.DisplayName, View) { PersonalTo = owner.Value });
        }
    }
}
