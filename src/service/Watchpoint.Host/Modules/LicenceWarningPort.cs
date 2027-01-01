using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Notifications.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>Carries the warnings about the licence to the notifications, which know the people, their addresses and the channels (spec LIC §10, NOT §5.1).</summary>
internal sealed class LicenceWarningPort(INotificationService notifications, INotificationReach reach) : ILicenceWarningPort
{
    public async Task<IReadOnlyList<WarnedPerson>> PeopleAsync(IReadOnlyList<WarningRecipient> recipients, CancellationToken ct) =>
        [.. (await reach.PeopleAsync([.. recipients.Select(Ref)], ct).ConfigureAwait(false)).Select(p => new WarnedPerson(Recipient(p.Recipient), p.Name, p.Problem, Address(p.Email), Address(p.Sms)))];

    public Task<IReadOnlyList<string>> NamesAsync(IReadOnlyList<WarningRecipient> recipients, CancellationToken ct) => reach.NamesAsync([.. recipients.Select(Ref)], ct);

    public async Task<IReadOnlyList<WarningChannel>> ChannelsAsync(CancellationToken ct) =>
        [.. from channel in await reach.ChannelsAsync(ct).ConfigureAwait(false) let kind = Kind(channel.Kind) where kind is not null select new WarningChannel(kind.Value, channel.Instance, channel.LicenceRoom)];

    public async Task SendAsync(LicenceWarning warning, CancellationToken ct)
    {
        var sent = await notifications.SendAsync(Request(warning), ct).ConfigureAwait(false);
        if (!sent.IsSuccess)
        {
            throw new InvalidOperationException(sent.Error.Code.Value);
        }
    }

    public async Task<IReadOnlyList<WarningOutcome>> OutcomesAsync(IReadOnlyCollection<Guid> requests, CancellationToken ct) =>
        [.. from message in await reach.MessagesAsync(requests, ct).ConfigureAwait(false)
            let kind = Kind(message.Channel)
            where kind is not null
            let status = Status(message.Status)
            select new WarningOutcome(message.RequestId, message.RecipientId, kind.Value, kind == WarningChannelKind.Webhook ? message.Address : null, status, message.UpdatedAt,
                status == WarningStatus.Waiting ? message.NextAttemptAt : null, message.Error)];

    internal static NotificationRequest Request(LicenceWarning warning)
    {
        ArgumentNullException.ThrowIfNull(warning);
        var model = new JsonObject();
        if (warning.Kind is { } kind)
        {
            var licence = new JsonObject { [LicenceNotices.Camel(kind)] = true };
            if (warning.LicenceId is { } id)
            {
                licence["id"] = id;
            }

            if (warning.Until is { } until)
            {
                licence["until"] = until;
            }

            // Only what is about the term: what happened to the servers of the site is not for somebody outside.
            if (warning.Problem is LicenceIssueKind.TermExpired or LicenceIssueKind.OnlineValidationOverdue)
            {
                licence["problem"] = new JsonObject { [LicenceNotices.Camel(warning.Problem.Value)] = true };
            }

            model["licence"] = licence;
        }

        var channel = warning.Channel switch
        {
            WarningChannelKind.Email => ChannelKind.Email,
            WarningChannelKind.Sms => ChannelKind.Sms,
            _ => ChannelKind.Webhook,
        };
        return new NotificationRequest(warning.Kind is null ? NotificationKind.LicenceTest : NotificationKind.LicenceWarning,
            [warning.To is { } person ? Ref(person) : new RecipientRef.Address(channel, warning.Webhook!)], [channel], null, JsonSerializer.SerializeToElement(model),
            NotificationPriority.Normal, new NotificationContext(warning.Id, new NotificationIssuer("Licensing")), Id: warning.Id);
    }

    private static RecipientRef Ref(WarningRecipient one) => one.Kind switch
    {
        WarningRecipientKind.User => new RecipientRef.User(UserId.From(one.Id)),
        WarningRecipientKind.Group => new RecipientRef.Group(UserGroupId.From(one.Id)),
        _ => new RecipientRef.Contact(new ContactId(one.Id)),
    };

    private static WarningRecipient Recipient(RecipientRef one) => one switch
    {
        RecipientRef.User u => new WarningRecipient(WarningRecipientKind.User, u.Id.Value),
        RecipientRef.Group g => new WarningRecipient(WarningRecipientKind.Group, g.Id.Value),
        RecipientRef.Contact c => new WarningRecipient(WarningRecipientKind.Contact, c.Id.Value),
        _ => throw new ArgumentOutOfRangeException(nameof(one)),
    };

    private static WarningAddress Address(AddressState state) => state switch
    {
        AddressState.Usable => WarningAddress.Usable,
        AddressState.NotVerified => WarningAddress.NotVerified,
        _ => WarningAddress.Missing,
    };

    private static WarningChannelKind? Kind(ChannelKind channel) => channel switch
    {
        ChannelKind.Email => WarningChannelKind.Email,
        ChannelKind.Sms => WarningChannelKind.Sms,
        ChannelKind.Webhook => WarningChannelKind.Webhook,
        _ => null,
    };

    private static WarningStatus Status(MessageStatus status) => status switch
    {
        MessageStatus.Sent or MessageStatus.Delivered => WarningStatus.Sent,
        MessageStatus.Failed or MessageStatus.DeadLetter => WarningStatus.Failed,
        MessageStatus.Suppressed => WarningStatus.NotSent,
        _ => WarningStatus.Waiting,
    };
}

/// <summary>Asks the licence whether the reason of a warning that waited still holds (spec NOT §7).</summary>
internal sealed class LicenceWarningsStillDue(ILicenceWarningsDue warnings) : INotificationStillDue
{
    public ValueTask<bool> IsAsync(Guid request, CancellationToken ct) => warnings.IsStillDueAsync(request, ct);
}
