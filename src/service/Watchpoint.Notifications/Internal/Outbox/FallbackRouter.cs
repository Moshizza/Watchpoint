using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// Critical fallback (spec NOT §7): after repeated failures a Critical message is also rendered for the recipient's next channel that has an
/// address (e-mail → SMS → push), and queued as a new message of the same request.
/// </summary>
internal sealed class FallbackRouter(
    OutboxStore outbox,
    NotificationConfigStore config,
    RecipientResolver recipients,
    VerifiedAddresses verified,
    MessageFactory messages,
    OutboxSignal signal,
    TimeProvider time,
    ILogger<FallbackRouter> logger)
{
    public async Task FallBackAsync(MessageRecord failed, IReadOnlyList<ChannelKind> remaining, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(failed);
        ArgumentNullException.ThrowIfNull(remaining);
        if (await outbox.GetRequestAsync(failed.RequestId, ct).ConfigureAwait(false) is not { } request)
        {
            return;
        }

        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var kind = new NotificationKind(request.Kind);
        ResolvedRecipient? recipient = failed.RecipientKind switch
        {
            "user" when failed.RecipientId is { } u => recipients.ForUser(UserId.From(u), kind,
                snapshot, await verified.GetAsync([u], false, ct).ConfigureAwait(false), now, out _),
            "contact" when failed.RecipientId is { } c => recipients.Resolve([new RecipientRef.Contact(new ContactId(c))], kind, snapshot,
                new HashSet<(Guid, ChannelKind, string)>(), now) is [var contact, ..] ? contact : null,
            _ => null,
        };
        if (recipient is null)
        {
            return;
        }

        using var model = JsonDocument.Parse(request.Model);
        var notification = new NotificationRequest(kind, [], null, request.TemplateKey, model.RootElement.Clone(), (NotificationPriority)request.Priority,
            NotificationsJson.Deserialize<NotificationContext>(request.Context)!);
        for (var i = 0; i < remaining.Count; i++)
        {
            var channel = remaining[i];
            if (recipient.AddressFor(channel) is not { } address || MessageFactory.Instance(snapshot, channel, address) is not { } instance
                || messages.Render(notification, recipient, channel, instance, snapshot) is not { } rendered)
            {
                continue;
            }

            var rest = remaining.Skip(i + 1).ToList();
            await outbox.AddAsync([new MessageRecord
            {
                Id = Guid.CreateVersion7(),
                RequestId = failed.RequestId,
                Kind = failed.Kind,
                RecipientKind = failed.RecipientKind,
                RecipientId = failed.RecipientId,
                RecipientLabel = failed.RecipientLabel,
                Address = address,
                Channel = (short)channel,
                ChannelInstance = instance.Document.InstanceId,
                Culture = rendered.Culture,
                TimeZone = recipient.TimeZone,
                Subject = rendered.Subject,
                Body = rendered.Body,
                TextBody = rendered.TextBody,
                Priority = failed.Priority,
                Status = (short)MessageStatus.Queued,
                NextAttemptAt = now,
                AlarmId = failed.AlarmId,
                DeviceId = failed.DeviceId,
                AlarmPartition = failed.AlarmPartition,
                OnDuty = failed.OnDuty,
                FallbackChannels = rest.Count > 0 ? NotificationsJson.Serialize(rest) : null,
                CreatedAt = now,
                UpdatedAt = now,
            }], ct).ConfigureAwait(false);
            if (logger.IsEnabled(LogLevel.Information))
            {
                NotificationsLog.FellBack(logger, failed.Id, (ChannelKind)failed.Channel, channel);
            }

            signal.Notify(instance.Document.InstanceId);
            return;
        }
    }
}
