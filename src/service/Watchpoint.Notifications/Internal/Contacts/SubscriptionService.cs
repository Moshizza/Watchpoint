using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Subscriptions;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Notifications.Internal.Contacts;

/// <summary>
/// Subscriptions (spec NOT §4.1): users manage their own with <c>operate.notifications.subscribe</c>; configurators manage anyone's with
/// <c>config.notifications.edit</c>. Filters are intersected with the subscriber's rights when a notification is sent, not here.
/// </summary>
internal sealed class SubscriptionService(NotificationConfigStore store, IRightsEvaluator rights, TimeProvider time, QuietCalendars calendars)
{
    public const string SubscribePermission = "operate.notifications.subscribe";
    public const string EditPermission = "config.notifications.edit";

    public async Task<Result<IReadOnlyList<Subscription>>> ListAsync(UserId actor, UserId owner, CancellationToken ct)
    {
        if (Authorize(actor, owner) is { } denied)
        {
            return denied;
        }

        return (await store.GetAsync(ct).ConfigureAwait(false)).Subscriptions.Where(s => s.User == owner).ToList();
    }

    public async Task<Result<Subscription>> SaveAsync(UserId actor, Subscription subscription, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (Authorize(actor, subscription.User) is { } denied)
        {
            return denied;
        }

        var saved = await store.SaveSubscriptionAsync(subscription, stored =>
            stored.Subscriptions.Any(s => s.Id == subscription.Id && s.User != subscription.User)
                ? Error.NotFound(NotificationErrors.SubscriptionNotFound, ("id", subscription.Id.Value))
                : Validate(subscription) ?? calendars.Refusal(subscription.QuietCalendar), ct).ConfigureAwait(false);
        return saved.IsSuccess ? subscription : saved.Error;
    }

    public async Task<Result> DeleteAsync(UserId actor, UserId owner, SubscriptionId id, CancellationToken ct)
    {
        if (Authorize(actor, owner) is { } denied)
        {
            return denied;
        }

        return await store.DeleteSubscriptionAsync(id, owner, ct).ConfigureAwait(false);
    }

    private Error? Authorize(UserId actor, UserId owner)
    {
        var now = time.GetUtcNow();
        if (actor == owner ? rights.HasPermission(actor, PermissionCode.FromTrusted(SubscribePermission), now) || rights.HasPermission(actor, PermissionCode.FromTrusted(EditPermission), now)
            : rights.HasPermission(actor, PermissionCode.FromTrusted(EditPermission), now))
        {
            return null;
        }

        return CommonErrors.Forbidden(PermissionCode.FromTrusted(actor == owner ? SubscribePermission : EditPermission));
    }

    private static Error? Validate(Subscription s)
    {
        var problems = new List<FieldError>();
        if (s.Kinds.Count == 0 || s.Kinds.Any(k => !k.IsValid))
        {
            problems.Add(FieldError.Create("/kinds", ErrorCode.FromTrusted(NotificationErrors.SubscriptionInvalid)));
        }

        if (s.Channels.Count == 0 || s.Channels.Any(c => c == ChannelKind.Webhook))
        {
            problems.Add(FieldError.Create("/channels", ErrorCode.FromTrusted(NotificationErrors.SubscriptionInvalid)));
        }

        return problems.Count > 0 ? Error.Validation(NotificationErrors.SubscriptionInvalid, problems) : null;
    }
}
