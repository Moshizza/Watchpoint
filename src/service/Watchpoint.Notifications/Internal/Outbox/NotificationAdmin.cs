using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// Operations of <c>System → Notifications</c> (spec NOT §7, §12): retry or discard dead letters, test a channel.
/// </summary>
internal sealed class NotificationAdmin(
    OutboxStore outbox,
    ChannelRegistry channels,
    NotificationConfigStore config,
    OutboxSignal signal,
    IAuditSink audit,
    TimeProvider time,
    ModemDesk modems)
{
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

        if (await modems.TurnAsync(instance!, ct).ConfigureAwait(false) != Turn.Mine)
        {
            return Error.Unavailable(NotificationErrors.ModemNotReady, ("instance", instance));
        }

        using var lease = await channels.LeaseAsync(instance!, ct).ConfigureAwait(false);
        if (lease?.Channel is not { } channel)
        {
            return Error.Unavailable(NotificationErrors.ChannelUnavailable, ("instance", instance));
        }

        if (channel.Kind == ChannelKind.Push)
        {
            address = actor.Value.ToString(); // One's own phones only.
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
