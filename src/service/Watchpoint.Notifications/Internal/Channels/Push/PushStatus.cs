using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Push;

namespace Watchpoint.Notifications.Internal.Channels.Push;

/// <inheritdoc cref="IPushStatus" />
internal sealed class PushStatus(PushSite site, PushPhones phones) : IPushStatus
{
    public async Task<PushHealth?> PushAsync(CancellationToken ct)
    {
        if (await site.GetAsync(ct).ConfigureAwait(false) is { } known)
        {
            return new PushHealth(known.Problem, known.ProblemSince, known.ThrottledAt, known.Problem is null ? await phones.CountLongPendingAsync(ct).ConfigureAwait(false) : 0);
        }

        // Nobody asked for push before the first phone.
        return (await phones.CountAsync(ct).ConfigureAwait(false)).All > 0 ? new PushHealth(NotificationErrors.PushNotRegistered, null, null, 0) : null;
    }
}
