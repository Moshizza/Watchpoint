using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Channels.Webhook;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// Operations of <c>System → Notifications</c> (spec NOT §7, §12): retry or discard dead letters, test a channel, and delivery callbacks
/// (signature checked) that mark messages delivered and post the alarm timeline record.
/// </summary>
internal sealed class NotificationAdmin(
    OutboxStore outbox,
    ChannelRegistry channels,
    NotificationConfigStore config,
    OutboxSignal signal,
    AlarmTimeline timeline,
    IAuditSink audit,
    TimeProvider time,
    ILogger<NotificationAdmin> logger,
    ISecretVault? vault = null)
{
    public static readonly TimeSpan CallbackTolerance = TimeSpan.FromMinutes(5);

    public async Task<Result> RetryAsync(Guid id, UserId actor, CancellationToken ct)
    {
        if (await outbox.GetAsync(id, ct).ConfigureAwait(false) is not { } message)
        {
            return Error.NotFound(NotificationErrors.MessageNotFound, ("id", id));
        }

        if (!await outbox.RetryAsync(id, time.GetUtcNow(), ct).ConfigureAwait(false))
        {
            return Error.Conflict(NotificationErrors.MessageNotDeadLetter, ("id", id));
        }

        if (message.ChannelInstance is { } instance)
        {
            signal.Notify(instance);
        }

        await AuditAsync("notifications.message.retried", id, actor, ct).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result> DiscardAsync(Guid id, UserId actor, CancellationToken ct)
    {
        if (await outbox.GetAsync(id, ct).ConfigureAwait(false) is null)
        {
            return Error.NotFound(NotificationErrors.MessageNotFound, ("id", id));
        }

        if (!await outbox.DiscardAsync(id, ct).ConfigureAwait(false))
        {
            return Error.Conflict(NotificationErrors.MessageNotDeadLetter, ("id", id));
        }

        await AuditAsync("notifications.message.discarded", id, actor, ct).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>Sends a test message through a channel instance (spec NOT §12, <c>POST /notifications/test</c>).</summary>
    public async Task<Result<ChannelTestResult>> TestAsync(string instance, string address, UserId actor, CancellationToken ct)
    {
        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        if (!snapshot.Channels.ContainsKey(instance ?? string.Empty))
        {
            return Error.NotFound(NotificationErrors.ChannelNotFound, ("instance", instance));
        }

        using var lease = await channels.LeaseAsync(instance!, ct).ConfigureAwait(false);
        if (lease?.Channel is not { } channel)
        {
            return Error.Unavailable(NotificationErrors.ChannelUnavailable, ("instance", instance));
        }

        var valid = channel.Kind switch
        {
            ChannelKind.Email => Configuration.ChannelValidator.EmailRegex().IsMatch(address ?? string.Empty),
            ChannelKind.Sms => Configuration.ChannelValidator.PhoneRegex().IsMatch(address ?? string.Empty),
            _ => true,
        };
        if (!valid)
        {
            return Error.Validation(NotificationErrors.AddressInvalid, [FieldError.Create("/address", ErrorCode.FromTrusted(NotificationErrors.AddressInvalid))]);
        }

        var result = await channel.TestAsync(address ?? string.Empty, ct).ConfigureAwait(false);
        await AuditAsync("notifications.channel.tested", snapshot.Channels[instance!].Id, actor, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// A delivery callback (spec NOT §7): provider <c>webhook</c> — the receiver of a webhook confirms delivery by posting
    /// <c>{ "messageId": "…", "status": "delivered" }</c> signed like our webhooks (<c>X-Watchpoint-Signature</c>, the endpoint's secret).
    /// SMS providers (Twilio, Vonage) add their own parsers in T5.05.
    /// </summary>
    public async Task<Result> CallbackAsync(string provider, string? instance, string body, string? signature, CancellationToken ct)
    {
        if (provider != "webhook" || instance is null || vault is null)
        {
            return Refused(provider);
        }

        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        if (!snapshot.Channels.TryGetValue(instance, out var channel) || channel.Document.Webhook?.SigningSecret is not { } secretId)
        {
            return Refused(provider);
        }

        var read = await vault.ReadAsync(secretId, new SecretOwner(NotificationsDbContext.ModuleName, channel.Id), "notifications.webhook.callback", ct).ConfigureAwait(false);
        if (!read.TryGetValue(out var secret, out _))
        {
            return Refused(provider);
        }

        bool valid;
        using (secret)
        {
            var now = time.GetUtcNow();
            valid = secret.Use(s => WebhookSignature.Verify(s, body, signature, now, CallbackTolerance));
        }

        if (!valid)
        {
            return Refused(provider);
        }

        Guid messageId;
        string? status;
        try
        {
            using var document = JsonDocument.Parse(body);
            messageId = document.RootElement.TryGetProperty("messageId", out var m) && Guid.TryParse(m.GetString(), out var g) ? g : Guid.Empty;
            status = document.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
        }
        catch (JsonException)
        {
            return Error.Validation(NotificationErrors.RequestInvalid, [FieldError.Create("/", ErrorCode.FromTrusted(NotificationErrors.RequestInvalid))]);
        }

        if (status != "delivered" || await outbox.GetAsync(messageId, ct).ConfigureAwait(false) is not { } message || message.ChannelInstance != instance)
        {
            return Error.NotFound(NotificationErrors.MessageNotFound, ("id", messageId));
        }

        var provided = message.ProviderMessageId ?? message.Id.ToString();
        if (message.ProviderMessageId is null)
        {
            await outbox.SetProviderIdAsync(message.Id, provided, ct).ConfigureAwait(false);
        }

        if (await outbox.MarkDeliveredAsync(provided, time.GetUtcNow(), ct).ConfigureAwait(false) is { } delivered)
        {
            await timeline.PostAsync(delivered, MessageStatus.Delivered, ct).ConfigureAwait(false);
            if (delivered.Kind == NotificationKind.AlarmSummary.Value)
            {
                await timeline.PostManyAsync(await outbox.SummarisedAsync(delivered.Id, ct).ConfigureAwait(false), MessageStatus.Delivered, null, ct).ConfigureAwait(false);
            }
        }

        return Result.Success();
    }

    private Error Refused(string provider)
    {
        NotificationsLog.CallbackRefused(logger, provider);
        return Error.Create(ErrorKind.Unauthenticated, NotificationErrors.CallbackInvalidSignature);
    }

    private ValueTask AuditAsync(string action, Guid id, UserId actor, CancellationToken ct) =>
        audit.WriteAsync(new AuditRecord(new AuditAction(action), AuditOutcome.Success, AuditActor.User(actor.Value, actor.Value.ToString()),
            [new AuditObjectRef(action.StartsWith("notifications.channel", StringComparison.Ordinal) ? "notifications.channel" : "notifications.message", id)], null, null), ct);
}

/// <summary>Purges messages older than the retention (spec NOT §13, default 90 days), once a day.</summary>
internal sealed class RetentionPurger(OutboxStore outbox, Microsoft.Extensions.Options.IOptions<NotificationsOptions> options, TimeProvider time, ILogger<RetentionPurger> logger,
    NotificationsReady? ready = null)
    : Microsoft.Extensions.Hosting.BackgroundService
{
    private static readonly TimeSpan LogKept = TimeSpan.FromDays(31);

    public async Task<int> PurgeAsync(CancellationToken ct)
    {
        var before = time.GetUtcNow() - options.Value.Retention;
        // A request must outlive the record of the log it came from (30 days at most, PIP §5.1): read again, the record would send it anew.
        var logged = time.GetUtcNow() - LogKept;
        var count = await outbox.PurgeAsync(before, before < logged ? before : logged, ct).ConfigureAwait(false);
        await outbox.PurgeCountersAsync(time.GetUtcNow().AddDays(-2), ct).ConfigureAwait(false);
        if (count > 0)
        {
            NotificationsLog.Purged(logger, count, before);
        }

        return count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24), time);
        try
        {
            if (ready is not null)
            {
                await ready.WaitAsync(stoppingToken).ConfigureAwait(false);
            }

            do
            {
                try
                {
                    await PurgeAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    NotificationsLog.WorkerFailed(logger, ex, "retention");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
    }
}
