using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>What happens to a message after an attempt (spec NOT §7).</summary>
/// <param name="Status">The new status.</param>
/// <param name="NextAttemptAt">The next attempt, for a retry.</param>
/// <param name="FallBack">Whether a Critical message now also goes to the recipient's next channel.</param>
internal sealed record RetryDecision(MessageStatus Status, DateTimeOffset? NextAttemptAt, bool FallBack);

/// <summary>
/// The retry policy (spec NOT §7): transient failures are retried after 10 s, 30 s, 2 min, 10 min, 30 min, then dead-lettered; permanent
/// failures fail at once; a Critical message that failed <c>CriticalFallbackAfter</c> times (or permanently) falls back to the next channel.
/// </summary>
/// <param name="delays">The retry delays.</param>
/// <param name="criticalFallbackAfter">The failures before a Critical message falls back.</param>
internal sealed class RetryPolicy(IReadOnlyList<TimeSpan> delays, int criticalFallbackAfter)
{
    public RetryDecision Decide(DeliveryOutcome outcome, int attempts, NotificationPriority priority, bool hasFallback, DateTimeOffset now)
    {
        if (outcome == DeliveryOutcome.Sent)
        {
            return new RetryDecision(MessageStatus.Sent, null, false);
        }

        var critical = priority == NotificationPriority.Critical && hasFallback;
        if (outcome == DeliveryOutcome.Permanent)
        {
            return new RetryDecision(MessageStatus.Failed, null, critical);
        }

        var fallBack = critical && attempts == criticalFallbackAfter;
        return attempts > delays.Count
            ? new RetryDecision(MessageStatus.DeadLetter, null, critical && attempts < criticalFallbackAfter)
            : new RetryDecision(MessageStatus.Queued, now + delays[attempts - 1], fallBack);
    }

    /// <summary>
    /// Classifies an HTTP status (webhooks, HTTP providers): 2xx sent; 408, 429 and 5xx transient; other 4xx permanent.
    /// </summary>
    public static DeliveryOutcome Classify(int status) => status switch
    {
        >= 200 and < 300 => DeliveryOutcome.Sent,
        408 or 429 or >= 500 => DeliveryOutcome.Transient,
        _ => DeliveryOutcome.Permanent,
    };
}
