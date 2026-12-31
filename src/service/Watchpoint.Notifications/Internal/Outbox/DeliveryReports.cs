using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Channels.Sms;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// What providers report after they took a message (spec NOT §7, §9.1), signed with a secret of the channel instance. Delivered: noted, with a line
/// on the alarm. Not delivered: the message failed after all, and what follows a failure follows now: another channel for Critical, the next call of
/// a roster, "nobody reached". A report that comes twice changes nothing.
/// </summary>
internal sealed class DeliveryReports(OutboxStore outbox, NotificationConfigStore config, AlarmTimeline timeline, FallbackRouter fallback, FinalFailures failures, IOptions<NotificationsOptions> options,
    TimeProvider time, ILogger<DeliveryReports> logger, ISecretVault? vault = null)
{
    private const string Webhook = "webhook";

    /// <summary>How old the signature of a webhook receiver or a generic provider may be.</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <summary>How long what follows a report may take after the provider hung up.</summary>
    public static readonly TimeSpan AfterRequest = TimeSpan.FromSeconds(10);

    /// <summary>Takes a report.</summary>
    /// <param name="provider">The provider in the address.</param>
    /// <param name="instance">The channel instance in the address.</param>
    /// <param name="messageId">The message in the address, for a provider that signs the address.</param>
    /// <param name="body">The body.</param>
    /// <param name="signature">The signature header.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success, also for a report that changes nothing.</returns>
    public async Task<Result> TakeAsync(string provider, string? instance, Guid messageId, string body, string? signature, CancellationToken ct)
    {
        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        if (instance is null || vault is null || !snapshot.Channels.TryGetValue(instance, out var channel))
        {
            return Refused(provider);
        }

        var sms = channel.Document.Sms;
        var reader = provider == Webhook ? SmsProviders.Find(SmsProviders.Generic) : sms?.Provider == provider ? SmsProviders.Find(provider) : null;
        var secretId = provider == Webhook ? channel.Document.Webhook?.SigningSecret : sms?.SigningSecret ?? (provider == SmsProviders.Twilio ? sms?.Secret : null);
        if (reader is null || secretId is not { } id || (sms is not null && string.IsNullOrWhiteSpace(sms.CallbackUrl)))
        {
            return Refused(provider);
        }

        var read = await vault.ReadAsync(id, new SecretOwner(NotificationsDbContext.ModuleName, channel.Id), "notifications.callback", ct).ConfigureAwait(false);
        if (!read.TryGetValue(out var secret, out _))
        {
            return Refused(provider);
        }

        SmsReport? report;
        using (secret)
        {
            var now = time.GetUtcNow();
            var url = sms is null ? string.Empty : SmsProviders.Callback(sms, instance, messageId)!;
            report = secret.Use(s => reader.Report(url, messageId, body, signature, s, now));
        }

        if (report is null)
        {
            return Refused(provider);
        }

        if (await outbox.GetAsync(report.MessageId, ct).ConfigureAwait(false) is not { } message || message.ChannelInstance != instance || (provider == Webhook && report.Delivered != true))
        {
            return Error.NotFound(NotificationErrors.MessageNotFound, ("id", report.MessageId));
        }

        // From here on the provider may hang up: a repeated report changes nothing, so what follows this one happens now.
        ct.ThrowIfCancellationRequested();
        using var noting = new OutlastingToken(AfterRequest, time, ct);
        if (report.Delivered == true)
        {
            await DeliveredAsync(message, noting.Token).ConfigureAwait(false);
        }
        else if (report.Delivered == false)
        {
            await FailedAsync(message, report.Error ?? "not delivered", noting.Token).ConfigureAwait(false);
        }

        return Result.Success();
    }

    private async Task DeliveredAsync(MessageRecord message, CancellationToken ct)
    {
        if (!await outbox.MarkDeliveredAsync(message.Id, time.GetUtcNow(), ct).ConfigureAwait(false))
        {
            return;
        }

        await timeline.PostAsync(message, MessageStatus.Delivered, ct).ConfigureAwait(false);
        if (message.Kind == NotificationKind.AlarmSummary.Value)
        {
            await timeline.PostManyAsync(await outbox.SummarisedAsync(message.Id, ct).ConfigureAwait(false), MessageStatus.Delivered, null, ct).ConfigureAwait(false);
        }
    }

    private async Task FailedAsync(MessageRecord message, string error, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (!await outbox.MarkNotDeliveredAsync(message.Id, error, now, ct).ConfigureAwait(false))
        {
            return;
        }

        NotificationsLog.Failed(logger, message.Id, message.ChannelInstance ?? string.Empty, nameof(DeliveryOutcome.Permanent), error, message.Attempts);
        message.Error = error;
        await timeline.PostAsync(message, MessageStatus.Failed, ct).ConfigureAwait(false);

        // Another channel, unless it was tried already while this one failed.
        if (message.Priority == (short)NotificationPriority.Critical && message.Attempts <= options.Value.CriticalFallbackAfter
            && message.FallbackChannels is { } channels && NotificationsJson.Deserialize<List<ChannelKind>>(channels) is { Count: > 0 } remaining)
        {
            await fallback.FallBackAsync(message, remaining, ct).ConfigureAwait(false);
        }

        await failures.FollowAsync(message, MessageStatus.Failed, error, now, ct).ConfigureAwait(false);
    }

    private Error Refused(string provider)
    {
        // The provider stands in the address, which anybody can write: only a known one goes to the log.
        NotificationsLog.CallbackRefused(logger, provider == Webhook || SmsProviders.Find(provider) is not null ? provider : "unknown");
        return Error.Create(ErrorKind.Unauthenticated, NotificationErrors.CallbackInvalidSignature);
    }
}
