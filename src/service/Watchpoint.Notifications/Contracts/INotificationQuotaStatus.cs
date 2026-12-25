namespace Watchpoint.Notifications.Contracts;

/// <summary>What the health dashboard shows of the quotas (spec NOT §11, HLT §5).</summary>
public interface INotificationQuotaStatus
{
    /// <summary>Reads how the quotas are used, for the whole site.</summary>
    /// <param name="since">The oldest refused message counted.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The state.</returns>
    Task<QuotaUse> QuotaUseAsync(DateTimeOffset since, CancellationToken ct);
}

/// <summary>How the quotas are used.</summary>
/// <param name="Waiting">Messages that wait for room.</param>
/// <param name="Refused">Critical messages that were not sent because the quota of the day was used up.</param>
/// <param name="Exceeded">Channel instances that sent more than the quota of the day, because the site lets Critical messages through.</param>
public sealed record QuotaUse(int Waiting, int Refused, IReadOnlyList<string> Exceeded);
