using MimeKit;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;

namespace Watchpoint.Notifications.Internal.Channels.Email;

/// <summary>
/// Builds the MIME message of an e-mail (spec NOT §8.1): <c>multipart/alternative</c> (text + HTML with the inline logo in
/// <c>multipart/related</c>), attachments in <c>multipart/mixed</c> up to the total limit (the rest left out and counted in
/// <c>X-Watchpoint-Attachments-Omitted</c>), <c>Message-ID</c> in the site's domain, <c>Auto-Submitted: auto-generated</c> and
/// <c>X-Watchpoint-Alarm</c>.
/// </summary>
internal static class MimeBuilder
{
    public const string LogoContentId = "logo";

    private static readonly Lazy<byte[]> _logo = new(() =>
    {
        using var stream = typeof(MimeBuilder).Assembly.GetManifestResourceStream("Watchpoint.Notifications.logo.png")!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    });

    public static MimeMessage Build(EmailSettings settings, ChannelMessage message, IReadOnlyList<AttachmentContent> attachments, long maxAttachmentBytes, DateTimeOffset date)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(attachments);
        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(settings.FromName ?? string.Empty, settings.From));
        mime.To.Add(new MailboxAddress(message.RecipientLabel == message.Address ? string.Empty : message.RecipientLabel, message.Address));
        if (settings.ReplyTo is { } replyTo)
        {
            mime.ReplyTo.Add(MailboxAddress.Parse(replyTo));
        }

        mime.Subject = message.Subject ?? string.Empty;
        var domain = settings.MessageIdDomain ?? settings.From.Split('@').LastOrDefault() ?? "watchpoint.local";
        mime.MessageId = message.MessageId.ToString("N") + "@" + domain;
        mime.Headers.Add("Auto-Submitted", "auto-generated");
        mime.Headers.Add("X-Auto-Response-Suppress", "All");
        if (message.AlarmId is { } alarm)
        {
            mime.Headers.Add("X-Watchpoint-Alarm", alarm.Value.ToString());
        }

        if (message.Priority == NotificationPriority.Critical)
        {
            mime.Priority = MessagePriority.Urgent;
        }

        var builder = new BodyBuilder();
        if (message.TextBody is { } text)
        {
            builder.TextBody = text;
            builder.HtmlBody = message.Body;
            var logo = builder.LinkedResources.Add("logo.png", _logo.Value, new ContentType("image", "png"));
            logo.ContentId = LogoContentId;
        }
        else
        {
            builder.TextBody = message.Body;
        }

        long total = 0;
        var omitted = 0;
        foreach (var attachment in attachments)
        {
            if (total + attachment.Content.Length > maxAttachmentBytes)
            {
                omitted++;
                continue;
            }

            total += attachment.Content.Length;
            builder.Attachments.Add(attachment.FileName, attachment.Content.ToArray(), ContentType.Parse(attachment.ContentType));
        }

        if (omitted > 0)
        {
            mime.Headers.Add("X-Watchpoint-Attachments-Omitted", omitted.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        mime.Body = builder.ToMessageBody();
        mime.Date = date;
        return mime;
    }
}
