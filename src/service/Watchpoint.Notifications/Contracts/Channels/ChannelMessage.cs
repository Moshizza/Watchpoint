using Watchpoint.Kernel.Ids;

namespace Watchpoint.Notifications.Contracts.Channels;

/// <summary>A rendered message for one recipient on one channel (spec NOT §7.1).</summary>
/// <param name="MessageId">The outbox message.</param>
/// <param name="Address">The address (e-mail address, phone, webhook endpoint instance id).</param>
/// <param name="RecipientLabel">The recipient's display name.</param>
/// <param name="Subject">The subject (e-mail).</param>
/// <param name="Body">The body: plain text, HTML (e-mail) or JSON (webhook).</param>
/// <param name="TextBody">The plain-text alternative of an HTML e-mail.</param>
/// <param name="Culture">The recipient's culture.</param>
/// <param name="Priority">The urgency.</param>
/// <param name="AlarmId">The alarm, for alarm kinds (<c>X-Watchpoint-Alarm</c>).</param>
/// <param name="Attachments">Files attached to e-mails.</param>
/// <param name="Kind">The kind; <see langword="null"/> for a test of the channel.</param>
/// <param name="CreatedAt">When it was made.</param>
public sealed record ChannelMessage(
    Guid MessageId,
    string Address,
    string RecipientLabel,
    string? Subject,
    string Body,
    string? TextBody,
    string Culture,
    NotificationPriority Priority,
    AlarmId? AlarmId = null,
    IReadOnlyList<FileId>? Attachments = null,
    NotificationKind? Kind = null,
    DateTimeOffset? CreatedAt = null);
