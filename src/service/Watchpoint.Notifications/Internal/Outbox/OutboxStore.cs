using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Paging;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// The durable outbox (spec NOT §7): requests and their messages are written in one transaction; workers claim batches in priority order
/// (Critical first) with <c>FOR UPDATE SKIP LOCKED</c> on PostgreSQL, so two workers never claim the same message; a claim is a lease that
/// expires when its worker dies (the message is claimed again after a restart).
/// </summary>
/// <param name="factory">The context factory.</param>
internal sealed class OutboxStore(IDbContextFactory<NotificationsDbContext> factory) : INotificationStatistics
{
    private static readonly short[] _open = [(short)MessageStatus.Held, (short)MessageStatus.Summarised, (short)MessageStatus.Queued, (short)MessageStatus.Sending];
    private static readonly short[] _reached = [.. _open, (short)MessageStatus.Sent, (short)MessageStatus.Delivered];

    /// <summary>How long a report that an SMS was not delivered still makes the next call of a roster without a step.</summary>
    public static readonly TimeSpan ReportsFor = TimeSpan.FromHours(4);

    /// <summary>Stores a request and its messages atomically.</summary>
    /// <returns><see langword="false"/> when a request with this id is stored already.</returns>
    public async Task<bool> EnqueueAsync(RequestRecord request, IReadOnlyList<MessageRecord> messages, CancellationToken ct, IReadOnlyList<RosterCallRecord>? calls = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Requests.Add(request);
        db.Messages.AddRange(messages);
        db.RosterCalls.AddRange(calls ?? []);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException) when (!ct.IsCancellationRequested)
        {
            // Another reader of the same cause was faster (a takeover)?
            if (await HasRequestAsync(request.Id, ct).ConfigureAwait(false))
            {
                return false;
            }

            throw;
        }
    }

    /// <summary>The calls of rosters that are due, the oldest first.</summary>
    public async Task<IReadOnlyList<RosterCallRecord>> DueCallsAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.RosterCalls.AsNoTracking().Where(c => c.DueAt <= now).OrderBy(c => c.DueAt).Take(limit).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Makes the calls due that follow a request whose messages to the people called all failed for good (spec NOT §10).</summary>
    /// <returns>Whether there is such a call: then somebody else is told, and the request did not reach nobody.</returns>
    public async Task<bool> CallNextAsync(Guid requestId, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var calls = await db.RosterCalls.AsNoTracking().Where(c => c.AfterId == requestId).Select(c => new { c.Id, c.People }).ToListAsync(ct).ConfigureAwait(false);
        if (calls.Count == 0)
        {
            return false;
        }

        var messages = await db.Messages.AsNoTracking().Where(m => m.RequestId == requestId && _reached.Contains(m.Status))
            .Select(m => new { m.RecipientKind, m.RecipientId, m.Channel, m.Address }).ToListAsync(ct).ConfigureAwait(false);
        var reached = messages.Select(m => NotificationRouter.RecipientKey(m.RecipientKind, m.RecipientId, m.Channel, m.Address)).ToHashSet(StringComparer.Ordinal);
        var next = calls.Where(c => !NotificationsJson.Deserialize<List<string>>(c.People)!.Exists(reached.Contains)).Select(c => c.Id).ToList();
        if (next.Count == 0)
        {
            return false;
        }

        await db.RosterCalls.Where(c => next.Contains(c.Id) && (c.DueAt == null || c.DueAt > now))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DueAt, now), ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Looks at the calls whose messages before them are all sent or failed: a call that waits for a failure goes when somebody was reached, and is
    /// made when nobody was and the node that saw it died before it could say so.
    /// </summary>
    public async Task SettleCallsAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        // A worker that has just noted a failure may still add the message on another channel.
        var quiet = now.AddMinutes(-1);
        List<Guid> settled;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            settled = await db.RosterCalls.AsNoTracking()
                .Where(c => !c.Settled && (c.DueAt == null || c.DueAt > now)
                    && !db.Messages.Any(m => m.RequestId == c.AfterId && (_open.Contains(m.Status) || m.UpdatedAt > quiet)))
                .Select(c => c.AfterId).Distinct().Take(limit).ToListAsync(ct).ConfigureAwait(false);
        }

        foreach (var request in settled)
        {
            await CallNextAsync(request, now, ct).ConfigureAwait(false);
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await db.RosterCalls.Where(c => c.AfterId == request).ExecuteUpdateAsync(s => s.SetProperty(c => c.Settled, true), ct).ConfigureAwait(false);
        }

        // An SMS that was sent may still be reported as not delivered: the call for that case stays a while.
        var reported = now - ReportsFor;
        var (sms, sent) = ((short)ChannelKind.Sms, (short)MessageStatus.Sent);
        await using var last = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await last.RosterCalls.Where(c => c.Settled && c.DueAt == null
                && !last.Messages.Any(m => m.RequestId == c.AfterId && m.Channel == sms && m.Status == sent && m.UpdatedAt > reported))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Removes a call that was made or is not needed any more.</summary>
    public async Task RemoveCallAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.RosterCalls.Where(c => c.Id == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Stores a request and takes it back: throws when the database is away, full or read-only, and only then.</summary>
    public async Task ProbeAsync(DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        db.Requests.Add(new RequestRecord { Id = Guid.CreateVersion7(), Kind = "probe", CreatedAt = at });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.RollbackAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Whether a request is stored.</summary>
    public async Task<bool> HasRequestAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Requests.AsNoTracking().AnyAsync(r => r.Id == id, ct).ConfigureAwait(false);
    }

    /// <summary>Adds messages to an existing request (fallback channel).</summary>
    public async Task AddAsync(IReadOnlyList<MessageRecord> messages, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Messages.AddRange(messages);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Whether a request with the key was stored since the instant.</summary>
    public async Task<bool> SeenAsync(string key, DateTimeOffset since, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Requests.AsNoTracking().AnyAsync(r => r.DedupKey == key && r.CreatedAt >= since, ct).ConfigureAwait(false);
    }

    /// <summary>Gets a request.</summary>
    public async Task<RequestRecord?> GetRequestAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Requests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Claims up to <paramref name="batch"/> due messages of a channel instance, most urgent first: queued messages whose next attempt is due,
    /// and messages whose claim lease expired (their worker stopped). Messages about the licence are left out unless they are asked for.
    /// </summary>
    public async Task<IReadOnlyList<MessageRecord>> ClaimAsync(string instance, DateTimeOffset now, int batch, TimeSpan lease, CancellationToken ct, bool licence = false)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var until = Until(now, lease);
        if (db.IsPostgres)
        {
            var rows = await db.Messages.FromSqlInterpolated($"""
                UPDATE wp_notifications.messages SET status = {(short)MessageStatus.Sending}, claimed_until = {until}, updated_at = {now}
                WHERE id IN (
                  SELECT id FROM wp_notifications.messages
                  WHERE channel_instance = {instance} AND (kind LIKE 'licence.%') = {licence}
                    AND ((status = {(short)MessageStatus.Queued} AND next_attempt_at <= {now}) OR (status = {(short)MessageStatus.Sending} AND claimed_until < {now}))
                  ORDER BY priority DESC, next_attempt_at, created_at
                  LIMIT {batch}
                  FOR UPDATE SKIP LOCKED)
                RETURNING *
                """).AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

            // UPDATE … RETURNING gives the rows in any order.
            return [.. rows.OrderByDescending(m => m.Priority).ThenBy(m => m.NextAttemptAt).ThenBy(m => m.CreatedAt)];
        }

        // Other providers (unit tests): the same selection, claimed one by one with a conditional update.
        var queued = (short)MessageStatus.Queued;
        var sending = (short)MessageStatus.Sending;
        var candidates = await db.Messages.AsNoTracking()
            .Where(m => m.ChannelInstance == instance && m.Kind.StartsWith("licence.") == licence && ((m.Status == queued && m.NextAttemptAt <= now) || (m.Status == sending && m.ClaimedUntil < now)))
            .OrderByDescending(m => m.Priority).ThenBy(m => m.NextAttemptAt).ThenBy(m => m.CreatedAt)
            .Take(batch).ToListAsync(ct).ConfigureAwait(false);
        var claimed = new List<MessageRecord>();
        foreach (var candidate in candidates)
        {
            var status = candidate.Status;
            var claimedUntil = candidate.ClaimedUntil;
            var updated = await db.Messages.Where(m => m.Id == candidate.Id && m.Status == status && m.ClaimedUntil == claimedUntil)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, sending).SetProperty(m => m.ClaimedUntil, until).SetProperty(m => m.UpdatedAt, now), ct)
                .ConfigureAwait(false);
            if (updated == 1)
            {
                candidate.Status = sending;
                candidate.ClaimedUntil = until;
                candidate.UpdatedAt = now;
                claimed.Add(candidate);
            }
        }

        return claimed;
    }

    /// <summary>
    /// Renews the claim of a message right before it is sent: the messages of a batch are sent one after the other, and the claim of the
    /// last ones may have ended by then.
    /// </summary>
    /// <param name="id">The message.</param>
    /// <param name="claim">The end of the claim held so far.</param>
    /// <param name="now">The instant.</param>
    /// <param name="lease">How long the new claim lasts.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The end of the new claim, or <see langword="null"/> when another worker has the message.</returns>
    public async Task<DateTimeOffset?> RenewAsync(Guid id, DateTimeOffset? claim, DateTimeOffset now, TimeSpan lease, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var until = Until(now, lease);
        var sending = (short)MessageStatus.Sending;
        var updated = await db.Messages.Where(m => m.Id == id && m.Status == sending && m.ClaimedUntil == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ClaimedUntil, until).SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
        return updated == 1 ? until : null;
    }

    /// <summary>The end of a claim, in the microseconds the database keeps: the claim is compared with it later.</summary>
    private static DateTimeOffset Until(DateTimeOffset now, TimeSpan lease)
    {
        var until = now + lease;
        return until.AddTicks(-(until.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    /// <summary>
    /// Records the outcome of an attempt. When the claim ended during the attempt and another worker took the message, only a success is
    /// recorded, and only while that worker has not finished: a late failure must not put a sent message back in the queue.
    /// </summary>
    /// <returns>Whether the outcome was recorded.</returns>
    public async Task<bool> CompleteAsync(Guid id, DateTimeOffset? claim, MessageStatus status, int attempts, DateTimeOffset? nextAttemptAt, string? providerMessageId, string? error,
        DateTimeOffset now, CancellationToken ct, bool summary = false)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var (sending, queued, sent) = ((short)MessageStatus.Sending, (short)MessageStatus.Queued, status == MessageStatus.Sent);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var recorded = await db.Messages
            .Where(m => m.Id == id && ((m.Status == sending && m.ClaimedUntil == claim) || (sent && (m.Status == sending || m.Status == queued))))
            .ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Status, (short)status)
            .SetProperty(m => m.Attempts, attempts)
            .SetProperty(m => m.NextAttemptAt, nextAttemptAt)
            .SetProperty(m => m.ClaimedUntil, (DateTimeOffset?)null)
            .SetProperty(m => m.ProviderMessageId, providerMessageId)
            .SetProperty(m => m.Error, error)
            .SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false) == 1;
        if (recorded && summary && status != MessageStatus.Queued)
        {
            // The messages it stands for share its fate.
            await db.Messages.Where(m => m.SummaryId == id && m.Status == (short)MessageStatus.Summarised)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, (short)status).SetProperty(m => m.Error, error).SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return recorded;
    }

    /// <summary>The messages a summary stands for.</summary>
    public async Task<IReadOnlyList<MessageRecord>> SummarisedAsync(Guid summary, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Messages.AsNoTracking().Where(m => m.SummaryId == summary).OrderBy(m => m.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Deletes the counters of windows that began before an instant.</summary>
    public async Task PurgeCountersAsync(DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.QuotaCounters.Where(c => c.WindowStart < before).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Notes that a request reached nobody, when no message of it was sent or can still be sent.</summary>
    /// <returns>Whether it was noted now: <see langword="false"/> when a message was sent or is waiting, or when it was noted before.</returns>
    public async Task<bool> MarkUnreachedAsync(Guid requestId, string reason, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Requests
            .Where(r => r.Id == requestId && r.Unreached == null && !db.Messages.Any(m => m.RequestId == requestId && _reached.Contains(m.Status)))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Unreached, reason), ct).ConfigureAwait(false) == 1;
    }

    /// <summary>The requests created since the instant that reached nobody.</summary>
    public async Task<UnreachedNotifications> UnreachedAsync(DateTimeOffset since, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var found = db.Requests.AsNoTracking().Where(r => r.Unreached != null && r.CreatedAt >= since);
        var count = await found.CountAsync(ct).ConfigureAwait(false);
        return new UnreachedNotifications(count,
            count == 0 ? null : await found.OrderByDescending(r => r.CreatedAt).Select(r => (DateTimeOffset?)r.CreatedAt).FirstOrDefaultAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Gets a message.</summary>
    public async Task<MessageRecord?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct).ConfigureAwait(false);
    }

    /// <summary>Puts a dead letter back in the queue (attempts reset).</summary>
    public async Task<bool> RetryAsync(Guid id, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var dead = (short)MessageStatus.DeadLetter;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await db.Messages.Where(m => m.Id == id && m.Status == dead).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Status, (short)MessageStatus.Queued)
            .SetProperty(m => m.Attempts, 0)
            .SetProperty(m => m.NextAttemptAt, now)
            .SetProperty(m => m.Error, (string?)null)
            .SetProperty(m => m.AdmittedAt, (DateTimeOffset?)null)
            .SetProperty(m => m.SummaryId, (Guid?)null)
            .SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false) != 1)
        {
            return false;
        }

        // A summary takes the messages it stands for with it.
        await db.Messages.Where(m => m.SummaryId == id && m.Status == dead)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, (short)MessageStatus.Summarised).SetProperty(m => m.Error, (string?)null).SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);

        // It may reach somebody now; if it fails again, it is noted again.
        await db.Requests.Where(r => r.Unreached != null && db.Messages.Any(m => (m.Id == id || m.SummaryId == id) && m.RequestId == r.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Unreached, (string?)null), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Deletes a dead letter.</summary>
    public async Task<bool> DiscardAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var dead = (short)MessageStatus.DeadLetter;
        return await db.Messages.Where(m => m.Id == id && m.Status == dead).ExecuteDeleteAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>Notes that a message was delivered (provider callback), with those a summary stands for.</summary>
    /// <returns>Whether it was noted now.</returns>
    public async Task<bool> MarkDeliveredAsync(Guid id, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var delivered = (short)MessageStatus.Delivered;
        return await db.Messages.Where(m => (m.Id == id || m.SummaryId == id) && m.Status != delivered)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, delivered).SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false) > 0;
    }

    /// <summary>Notes that a message that had failed was sent after all, in the background, with those a summary stands for.</summary>
    /// <returns>The messages for which it was noted now.</returns>
    public async Task<IReadOnlyList<MessageRecord>> MarkSentLateAsync(Guid id, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var (failed, dead) = ((short)MessageStatus.Failed, (short)MessageStatus.DeadLetter);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var late = await db.Messages.AsNoTracking().Where(m => (m.Id == id || m.SummaryId == id) && (m.Status == failed || m.Status == dead)).ToListAsync(ct).ConfigureAwait(false);
        var (ids, requests) = (late.ConvertAll(m => m.Id), late.ConvertAll(m => m.RequestId));
        await db.Messages.Where(m => ids.Contains(m.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, (short)MessageStatus.Sent).SetProperty(m => m.Error, (string?)null).SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
        await db.Requests.Where(r => requests.Contains(r.Id) && r.Unreached != null).ExecuteUpdateAsync(s => s.SetProperty(r => r.Unreached, (string?)null), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return late;
    }

    /// <summary>Notes that a message the provider had taken was not delivered after all (provider callback), with those a summary stands for.</summary>
    /// <returns>Whether it was noted now.</returns>
    public async Task<bool> MarkNotDeliveredAsync(Guid id, string error, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var (sent, sending, summarised) = ((short)MessageStatus.Sent, (short)MessageStatus.Sending, (short)MessageStatus.Summarised);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Sending: the report was faster than the answer to our request.
        if (await db.Messages.Where(m => m.Id == id && (m.Status == sent || m.Status == sending))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, (short)MessageStatus.Failed).SetProperty(m => m.Error, error).SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false) != 1)
        {
            return false;
        }

        await db.Messages.Where(m => m.SummaryId == id && (m.Status == sent || m.Status == summarised))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, (short)MessageStatus.Failed).SetProperty(m => m.Error, error).SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);

        // If this node dies before it makes the next call, the sweep does.
        await db.RosterCalls.Where(c => db.Messages.Any(m => (m.Id == id || m.SummaryId == id) && m.RequestId == c.AfterId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Settled, false), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The messages of some requests.</summary>
    public async Task<IReadOnlyList<MessageRecord>> OfRequestsAsync(IReadOnlyCollection<Guid> requests, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var messages = new List<MessageRecord>();
        foreach (var some in requests.Distinct().Chunk(500))
        {
            messages.AddRange(await db.Messages.AsNoTracking().Where(m => some.Contains(m.RequestId)).ToListAsync(ct).ConfigureAwait(false));
        }

        return messages;
    }

    /// <summary>Queries messages, newest first (cursor: the number of messages already returned).</summary>
    public async Task<Page<MessageRecord>> QueryAsync(NotificationQuery query, PageRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var q = db.Messages.AsNoTracking().AsQueryable();
        if (query.Status is { } status)
        {
            q = q.Where(m => m.Status == (short)status);
        }

        if (query.Channel is { } channel)
        {
            q = q.Where(m => m.Channel == (short)channel);
        }

        if (query.AlarmId is { } alarm)
        {
            var id = alarm.Value;
            q = q.Where(m => m.AlarmId == id);
        }

        if (query.From is { } from)
        {
            q = q.Where(m => m.CreatedAt >= from);
        }

        if (query.To is { } to)
        {
            q = q.Where(m => m.CreatedAt < to);
        }

        var skip = page.Cursor is { } cursor && int.TryParse(cursor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 0;
        var limit = Math.Clamp(page.Limit, 1, 1000);
        var items = await q.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Skip(skip).Take(limit + 1).ToListAsync(ct).ConfigureAwait(false);
        var next = items.Count > limit ? (skip + limit).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return new Page<MessageRecord>(items.Take(limit).ToList(), next);
    }

    /// <summary>Deletes messages created before an instant, and the requests created before another one; those between keep only their id (retention).</summary>
    public async Task<int> PurgeAsync(DateTimeOffset before, DateTimeOffset requestsBefore, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var queued = (short)MessageStatus.Queued;
        var sending = (short)MessageStatus.Sending;
        var held = (short)MessageStatus.Held;
        var summarised = (short)MessageStatus.Summarised;
        var count = await db.Messages.Where(m => m.CreatedAt < before && m.Status != queued && m.Status != sending && m.Status != held && m.Status != summarised).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.Requests.Where(r => r.CreatedAt < requestsBefore && !db.Messages.Any(m => m.RequestId == r.Id) && !db.RosterCalls.Any(c => c.RequestId == r.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        // Those that stay longer, and that no call of a roster needs, keep their id, not what the message said.
        await db.Requests.Where(r => r.CreatedAt < before && r.Model != "{}" && !db.Messages.Any(m => m.RequestId == r.Id) && !db.RosterCalls.Any(c => c.RequestId == r.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Model, "{}"), ct).ConfigureAwait(false);
        return count;
    }

    /// <summary>Removes the personal data of a recipient from the history (privacy erasure): address, label and bodies.</summary>
    public async Task<int> EraseRecipientAsync(Guid recipient, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Messages.Where(m => m.RecipientId == recipient).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Address, "erased")
            .SetProperty(m => m.RecipientLabel, "erased")
            .SetProperty(m => m.Subject, (string?)null)
            .SetProperty(m => m.Body, string.Empty)
            .SetProperty(m => m.TextBody, (string?)null)
            .SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
    }

    /// <summary>The number of queued messages per channel instance.</summary>
    public async Task<Dictionary<string, int>> DepthAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var queued = (short)MessageStatus.Queued;
        return await db.Messages.AsNoTracking().Where(m => m.Status == queued && m.ChannelInstance != null)
            .GroupBy(m => m.ChannelInstance!).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, StringComparer.Ordinal, ct).ConfigureAwait(false);
    }
}
