using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Subscriptions;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>
/// Matches subscriptions against a request (spec NOT §4.1): enabled, kind listed, priority at least the minimum, location within one of the
/// subtrees, category and device type listed (empty lists match all). None for the kinds that are for their recipients alone. Rights are intersected by the router's visibility check.
/// </summary>
/// <param name="ancestors">The ancestors of a location, itself first (registry).</param>
internal sealed class SubscriptionMatcher(Func<LocationId, IEnumerable<LocationId>> ancestors)
{
    public IEnumerable<Subscription> Match(IEnumerable<Subscription> subscriptions, NotificationRequest request)
    {
        ArgumentNullException.ThrowIfNull(subscriptions);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind.RecipientsOnly)
        {
            yield break;
        }

        foreach (var s in subscriptions)
        {
            if (s.Enabled && s.Kinds.Contains(request.Kind) && Matches(s.Filter, request))
            {
                yield return s;
            }
        }
    }

    private bool Matches(SubscriptionFilter filter, NotificationRequest request)
    {
        var context = request.Context;
        if (request.Priority < filter.MinPriority)
        {
            return false;
        }

        if (filter.Locations.Count > 0
            && (context.LocationId is not { } location || !ancestors(location).Any(filter.Locations.Contains)))
        {
            return false;
        }

        if (filter.Categories.Count > 0 && (context.Category is not { } category || !filter.Categories.Contains(category, StringComparer.Ordinal)))
        {
            return false;
        }

        return filter.DeviceTypes.Count == 0 || (context.DeviceType is { } type && filter.DeviceTypes.Contains(type, StringComparer.Ordinal));
    }
}
