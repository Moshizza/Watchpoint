using Watchpoint.Api.Contracts.Live;
using Watchpoint.Testing.Async;

namespace Watchpoint.Testing.Live;

/// <summary>Waits for the delivery of the changes made so far: a topic delivers them on a task of the subscription (spec API §8.4).</summary>
internal static class LiveDelivery
{
    /// <summary>Completes when the subscription has handled every change its topic published before the call.</summary>
    public static Task SettledAsync(this ILiveSubscription subscription) =>
        Eventually.UntilAsync(() => ((LiveSubscription)subscription).IsUpToDate, because: "changes are still to be delivered");
}
