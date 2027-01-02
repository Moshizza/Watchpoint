using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>What the gate decided about a message.</summary>
internal enum Admission
{
    /// <summary>It is sent now, and counted.</summary>
    Send,

    /// <summary>It waits: for the summary of a flood, or for room in the quota.</summary>
    Waits,

    /// <summary>It is not sent: the quota has no room, and waiting makes no sense.</summary>
    Refused,

    /// <summary>Another worker has it.</summary>
    Lost,
}

/// <summary>The limits of a channel instance (spec NOT §11); <see langword="null"/> = no limit.</summary>
/// <param name="PerHour">Messages in an hour.</param>
/// <param name="PerDay">Messages in a day (UTC).</param>
/// <param name="PerRecipientPerHour">Messages to one address in an hour.</param>
/// <param name="CriticalBeyondQuota">Whether Critical messages are sent beyond the quota of the day.</param>
internal sealed record QuotaLimits(int? PerHour, int? PerDay, int? PerRecipientPerHour, bool CriticalBeyondQuota)
{
    public const int LeastReserve = 20;

    /// <summary>Gets what the other priorities may use of the day: 20 % of it, and at least 20 messages, are kept for Critical.</summary>
    public int? PerDayForOthers => PerDay is { } day ? Math.Max(0, day - Math.Max(LeastReserve, (int)Math.Ceiling(day * 0.2))) : null;

    /// <summary>What messages that give way (<see cref="NotificationKind.GivesWay"/>) may use of a limit, those about the licence and those of scripts each: a tenth of it, at least one.</summary>
    public static int? ShareOf(int? limit) => limit is { } l ? Math.Max(1, l / 10) : null;

    /// <summary>Up to where a limit may be used with such a message: a quarter stays free.</summary>
    public static int? WithQuarterFree(int? limit) => limit is { } l ? (int)(l * 3L / 4) : null;

    /// <summary>Gets up to where the day may be used with such a message: what is kept for Critical stays free, too.</summary>
    public int? SharePerDay => PerDayForOthers is { } others ? Math.Min(others, WithQuarterFree(PerDay)!.Value) : null;

    /// <summary>Gets whether such a message can go out at all, when nothing else is sent.</summary>
    public bool ShareFits => SharePerDay is not <= 0 && WithQuarterFree(PerHour) is not <= 0 && WithQuarterFree(PerRecipientPerHour) is not <= 0;

    public static QuotaLimits Of(ChannelDocument channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var (hour, day, recipient) = channel.Kind switch
        {
            ChannelKind.Sms => ((int?)100, (int?)500, (int?)20),
            ChannelKind.Email => (2000, null, null),
            _ => (null, null, null),
        };
        var set = channel.Quota;
        return new QuotaLimits(set?.PerHour ?? hour, set?.PerDay ?? day, set?.PerRecipientPerHour ?? recipient, set?.CriticalBeyondQuota ?? false);
    }
}

/// <summary>
/// Decides, right before a message is sent, whether it may go (spec NOT §11): too many alarm messages to one address wait for a summary,
/// what goes beyond a quota waits for room. Critical messages and those to somebody on duty are refused instead, so that another channel or the next person is tried at once.
/// The counters are rows of the database, taken in one transaction with the message: they hold for the whole site, and a message is counted once,
/// also when it is tried again or its node dies.
/// </summary>
internal sealed class QuotaGate(
    IDbContextFactory<NotificationsDbContext> factory,
    NotificationConfigStore config,
    IOptions<NotificationsOptions> options,
    TimeProvider time,
    ILogger<QuotaGate> logger,
    ISystemEventPublisher? events = null) : INotificationQuotaStatus
{
    public const string EventKind = "notifications.quotaReached";

    /// <summary>Why a message waits, in its <c>error</c>.</summary>
    public const string Flood = "flood", Quota = "quota", Room = "licence_room", ScriptRoom = "script_room";

    /// <summary>How long a message that is not summarised waits for room.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromHours(24);

    public static readonly SystemEventDefinition Definition =
        SystemEventDefinition.Create(EventKind, Severity.Warning, [], ("channel", "string"), ("limit", "string"), ("critical", "boolean"));

    /// <summary>Whether many alarm messages of an instance may become one: not when a program reads them (a generic webhook, an own body).</summary>
    public static bool Summarises(ChannelDocument channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return channel.Kind != ChannelKind.Webhook || channel.Webhook is { BodyTemplate: null or "", Preset: "teams" or "slack" };
    }

    /// <summary>Decides about a claimed message.</summary>
    public async Task<Admission> AdmitAsync(MessageRecord message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.AdmittedAt is not null || message.ChannelInstance is not { } instance
            || !(await config.GetAsync(ct).ConfigureAwait(false)).Channels.TryGetValue(instance, out var stored))
        {
            return Admission.Send; // Counted before, or its channel is gone: then it fails with that reason.
        }

        var channel = stored.Document;
        var now = time.GetUtcNow();
        var kind = new NotificationKind(message.Kind);
        var critical = message.Priority == (short)NotificationPriority.Critical;
        var summarised = kind.IsAlarm && kind != NotificationKind.AlarmSummary && Summarises(channel);
        string limit;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        await using (var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var flood = options.Value.Flood;
            var waited = message.OnDuty && message.Error == Quota; // For the window already; then there was no room.
            if (summarised && !waited && flood is { Threshold: > 0, Window.Ticks: > 0 })
            {
                var start = Start(now, flood.Window);
                if (!await TakeAsync(db, Key("flood", instance, message.Address), start, critical ? null : flood.Threshold, ct).ConfigureAwait(false))
                {
                    var held = await WaitAsync(db, message, MessageStatus.Held, start + flood.Window, Flood, now, ct).ConfigureAwait(false);
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                    return held ? Admission.Waits : Admission.Lost;
                }
            }

            var full = kind.GivesWay
                ? await TakeShareAsync(db, kind, channel, message.Address, now, ct).ConfigureAwait(false)
                : await TakeQuotaAsync(db, channel, message.Address, critical, now, ct).ConfigureAwait(false);
            if (full is not { } reached)
            {
                if (await db.Messages.Where(m => m.Id == message.Id && m.Status == (short)MessageStatus.Sending && m.ClaimedUntil == message.ClaimedUntil)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.AdmittedAt, now), ct).ConfigureAwait(false) != 1)
                {
                    return Admission.Lost; // Nothing is counted: the transaction is rolled back.
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return Admission.Send;
            }

            limit = reached;
        }

        if (kind.GivesWay)
        {
            // The quota is not used up, and nobody is warned of it: these messages wait so that the others have room.
            if (now - message.CreatedAt > LongestWait)
            {
                return Admission.Refused;
            }

            await using var later = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            return await WaitAsync(later, message, MessageStatus.Queued, NextHour(now), kind.IsLicence ? Room : ScriptRoom, now, ct).ConfigureAwait(false) ? Admission.Waits : Admission.Lost;
        }

        await AnnounceAsync(instance, limit, critical, now, ct).ConfigureAwait(false);
        if (critical || message.OnDuty || kind == NotificationKind.ContactVerification || (!summarised && now - message.CreatedAt > LongestWait))
        {
            return Admission.Refused;
        }

        await using var waits = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await WaitAsync(waits, message, summarised ? MessageStatus.Held : MessageStatus.Queued, NextHour(now), Quota, now, ct).ConfigureAwait(false)
            ? Admission.Waits
            : Admission.Lost;
    }

    /// <summary>Counts one message to an address, unless a limit is reached.</summary>
    /// <returns>The limit that is reached (<c>day</c>, <c>hour</c>, <c>recipient</c>; the caller rolls back), or <see langword="null"/>.</returns>
    public static async Task<string?> TakeQuotaAsync(NotificationsDbContext db, ChannelDocument channel, string address, bool critical, DateTimeOffset now, CancellationToken ct)
    {
        // Critical has no limit by the hour, neither of the channel nor of the recipient. The rows are always taken in this order.
        var limits = QuotaLimits.Of(channel);
        var day = !critical ? limits.PerDayForOthers : limits.CriticalBeyondQuota ? null : limits.PerDay;
        if (!await TakeAsync(db, Key("day", channel.InstanceId), Start(now, TimeSpan.FromDays(1)), day, ct).ConfigureAwait(false))
        {
            return "day";
        }

        var hour = Start(now, TimeSpan.FromHours(1));
        if (!await TakeAsync(db, Key("hour", channel.InstanceId), hour, critical ? null : limits.PerHour, ct).ConfigureAwait(false))
        {
            return "hour";
        }

        return limits.PerRecipientPerHour is null
            || await TakeAsync(db, Key("recipient", channel.InstanceId, address), hour, critical ? null : limits.PerRecipientPerHour, ct).ConfigureAwait(false) ? null : "recipient";
    }

    /// <summary>
    /// Counts one message that gives way (spec NOT §11). A quota can be a limit of the provider or of the costs, so it is never exceeded for one; and the room is for
    /// the alarms: those about the licence and those of scripts each take a tenth of each limit at most, and only while a quarter of it stays free.
    /// </summary>
    /// <returns>As <see cref="TakeQuotaAsync"/>.</returns>
    private static async Task<string?> TakeShareAsync(NotificationsDbContext db, NotificationKind kind, ChannelDocument channel, string address, DateTimeOffset now, CancellationToken ct)
    {
        // Their own counters first, then those of all in the order of TakeQuotaAsync: nobody waits for the other in a circle.
        var own = kind.IsLicence ? "licence" : "script";
        var limits = QuotaLimits.Of(channel);
        var (day, hour) = (Start(now, TimeSpan.FromDays(1)), Start(now, TimeSpan.FromHours(1)));
        (string Limit, string Scope, DateTimeOffset Start, int? Below)[] counters =
        [
            ("day", Key(own + "Day", channel.InstanceId), day, QuotaLimits.ShareOf(limits.PerDay)),
            ("hour", Key(own + "Hour", channel.InstanceId), hour, QuotaLimits.ShareOf(limits.PerHour)),
            ("day", Key("day", channel.InstanceId), day, limits.SharePerDay),
            ("hour", Key("hour", channel.InstanceId), hour, QuotaLimits.WithQuarterFree(limits.PerHour)),
        ];
        foreach (var counter in counters)
        {
            if (!await TakeAsync(db, counter.Scope, counter.Start, counter.Below, ct).ConfigureAwait(false))
            {
                return counter.Limit;
            }
        }

        return limits.PerRecipientPerHour is null
            || await TakeAsync(db, Key("recipient", channel.InstanceId, address), hour, QuotaLimits.WithQuarterFree(limits.PerRecipientPerHour), ct).ConfigureAwait(false) ? null : "recipient";
    }

    public static DateTimeOffset NextHour(DateTimeOffset now) => Start(now, TimeSpan.FromHours(1)).AddHours(1);

    /// <summary>Says that a quota is reached: once an hour for a channel in the whole site, and once more when it stops Critical messages.</summary>
    public async Task AnnounceAsync(string instance, string limit, bool critical, DateTimeOffset now, CancellationToken ct)
    {
        if (!await OnceAnHourAsync(critical ? "saidCritical" : "said", instance, now, ct).ConfigureAwait(false))
        {
            return;
        }

        NotificationsLog.QuotaReached(logger, instance, limit, critical);
        if (events is null)
        {
            return;
        }

        try
        {
            await events.PublishAsync(EventKind, new Dictionary<string, WpValue>
            {
                ["channel"] = WpValue.String(instance),
                ["limit"] = WpValue.String(limit),
                ["critical"] = WpValue.Bool(critical),
            }, null, RecordOrigin.System, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            NotificationsLog.HookFailed(logger, ex, EventKind);
        }
    }

    /// <summary>Whether something is said now: once an hour for a channel, by one of the nodes.</summary>
    public async Task<bool> OnceAnHourAsync(string what, string instance, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await TakeAsync(db, Key(what, instance), Start(now, TimeSpan.FromHours(1)), 1, ct).ConfigureAwait(false);
    }

    public async Task<QuotaUse> QuotaUseAsync(DateTimeOffset since, CancellationToken ct)
    {
        var channels = (await config.GetAsync(ct).ConfigureAwait(false)).Channels.Values.Select(c => c.Document).ToDictionary(c => c.InstanceId, StringComparer.Ordinal);
        var names = channels.Keys.ToList();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        short[] waiting = [(short)MessageStatus.Held, (short)MessageStatus.Queued];
        var waits = await db.Messages.AsNoTracking().CountAsync(m => names.Contains(m.ChannelInstance!) && waiting.Contains(m.Status) && m.Error == Quota, ct).ConfigureAwait(false);
        var refused = await db.Messages.AsNoTracking().CountAsync(m => m.CreatedAt >= since && m.Status == (short)MessageStatus.Failed
            && m.Priority == (short)NotificationPriority.Critical && m.Error == NotificationErrors.QuotaExceeded, ct).ConfigureAwait(false);
        var today = Start(time.GetUtcNow(), TimeSpan.FromDays(1));
        var keys = names.ConvertAll(n => Key("day", n));
        var used = await db.QuotaCounters.AsNoTracking().Where(c => c.WindowStart == today && keys.Contains(c.Scope)).ToDictionaryAsync(c => c.Scope, c => c.Count, ct).ConfigureAwait(false);
        return new QuotaUse(waits, refused, [.. channels.Values.Where(c => used.GetValueOrDefault(Key("day", c.InstanceId)) > QuotaLimits.Of(c).PerDay)
            .Select(c => c.InstanceId).Order(StringComparer.Ordinal)]);
    }

    private static async Task<bool> WaitAsync(NotificationsDbContext db, MessageRecord message, MessageStatus status, DateTimeOffset until, string reason, DateTimeOffset now, CancellationToken ct) =>
        await db.Messages.Where(m => m.Id == message.Id && m.Status == (short)MessageStatus.Sending && m.ClaimedUntil == message.ClaimedUntil)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, (short)status)
                .SetProperty(m => m.NextAttemptAt, until)
                .SetProperty(m => m.ClaimedUntil, (DateTimeOffset?)null)
                .SetProperty(m => m.Error, reason)
                .SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false) == 1;

    /// <summary>Adds one to a counter unless it is at its limit; the row stays locked until the transaction ends.</summary>
    private static async Task<bool> TakeAsync(NotificationsDbContext db, string scope, DateTimeOffset start, int? limit, CancellationToken ct)
    {
        var below = limit ?? int.MaxValue;
        for (var there = false; ; there = true)
        {
            if (await db.QuotaCounters.Where(c => c.Scope == scope && c.WindowStart == start && c.Count < below)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Count, c => c.Count + 1), ct).ConfigureAwait(false) == 1)
            {
                return true;
            }

            if (there)
            {
                return false;
            }

            if (await db.QuotaCounters.AnyAsync(c => c.Scope == scope && c.WindowStart == start, ct).ConfigureAwait(false))
            {
                continue; // It is full, or another node began it since the update: only a second update can tell.
            }

            if (db.IsPostgres)
            {
                // Another node may insert it at the same time: that must not end the transaction.
                await db.Database.ExecuteSqlAsync($"INSERT INTO wp_notifications.quota_counters (scope, window_start, count) VALUES ({scope}, {start}, 0) ON CONFLICT DO NOTHING", ct).ConfigureAwait(false);
            }
            else
            {
                db.QuotaCounters.Add(new QuotaCounterRecord { Scope = scope, WindowStart = start });
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private static DateTimeOffset Start(DateTimeOffset now, TimeSpan window) => new(now.UtcTicks - (now.UtcTicks % window.Ticks), TimeSpan.Zero);

    private static string Key(string what, string instance) => what + "|" + instance;

    /// <summary>The key of an address: a hash, no personal data in the counters.</summary>
    private static string Key(string what, string instance, string address) =>
        Key(what, instance) + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.ToUpperInvariant())))[..32];
}
