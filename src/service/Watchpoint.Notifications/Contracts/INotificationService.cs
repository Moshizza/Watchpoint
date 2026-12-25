using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Notifications.Contracts;

/// <summary>The status of an outbox message (spec NOT §7).</summary>
public enum MessageStatus
{
    /// <summary>Waiting for (another) attempt.</summary>
    Queued,

    /// <summary>Claimed by a worker.</summary>
    Sending,

    /// <summary>Accepted by the provider.</summary>
    Sent,

    /// <summary>Delivery confirmed by a provider callback.</summary>
    Delivered,

    /// <summary>Failed permanently.</summary>
    Failed,

    /// <summary>Failed after the last retry.</summary>
    DeadLetter,

    /// <summary>Not sent (quiet hours, maintenance).</summary>
    Suppressed,

    /// <summary>Waiting for a summary: too many messages at once, or no room in the quota (spec NOT §11).</summary>
    Held,

    /// <summary>Part of a summary that is not sent yet; then it has the status of the summary.</summary>
    Summarised,
}

/// <summary>Filters of the message history.</summary>
/// <param name="Status">The status.</param>
/// <param name="Channel">The channel.</param>
/// <param name="AlarmId">The alarm.</param>
/// <param name="From">Created at or after.</param>
/// <param name="To">Created before.</param>
public sealed record NotificationQuery(MessageStatus? Status = null, ChannelKind? Channel = null, AlarmId? AlarmId = null, DateTimeOffset? From = null, DateTimeOffset? To = null);

/// <summary>An outbox message as the API shows it.</summary>
/// <param name="Id">The message.</param>
/// <param name="RequestId">The request.</param>
/// <param name="Kind">The notification kind.</param>
/// <param name="RecipientKind">user, contact, address.</param>
/// <param name="RecipientId">The user or contact.</param>
/// <param name="RecipientLabel">The display name or address.</param>
/// <param name="Address">The address used.</param>
/// <param name="Channel">The channel.</param>
/// <param name="ChannelInstance">The channel instance.</param>
/// <param name="Subject">The rendered subject.</param>
/// <param name="Priority">The urgency.</param>
/// <param name="Status">The status.</param>
/// <param name="Attempts">The attempts so far.</param>
/// <param name="NextAttemptAt">The next attempt.</param>
/// <param name="ProviderMessageId">The provider's id.</param>
/// <param name="Error">The last error.</param>
/// <param name="AlarmId">The alarm.</param>
/// <param name="CreatedAt">Created.</param>
/// <param name="UpdatedAt">Last change.</param>
public sealed record NotificationMessageDto(
    Guid Id,
    Guid RequestId,
    string Kind,
    string RecipientKind,
    Guid? RecipientId,
    string RecipientLabel,
    string Address,
    ChannelKind Channel,
    string? ChannelInstance,
    string? Subject,
    NotificationPriority Priority,
    MessageStatus Status,
    int Attempts,
    DateTimeOffset? NextAttemptAt,
    string? ProviderMessageId,
    string? Error,
    Guid? AlarmId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Sends notifications (spec NOT §4).</summary>
public interface INotificationService
{
    /// <summary>Routes a request and stores its messages in the outbox; returns after the durable enqueue.</summary>
    /// <param name="request">The request.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The ticket, or <c>notifications.request.invalid</c>, <c>notifications.address.forbidden</c>.</returns>
    Task<Result<NotificationTicket>> SendAsync(NotificationRequest request, CancellationToken ct);

    /// <summary>Queries the outbox and history, newest first.</summary>
    /// <param name="query">The filters.</param>
    /// <param name="page">The page.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The messages.</returns>
    Task<Page<NotificationMessageDto>> QueryAsync(NotificationQuery query, PageRequest page, CancellationToken ct);
}
