using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Paging;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// The durable outbox (spec NOT §7): requests and their messages are written in one transaction; workers claim batches in priority order
/// (Critical first) with <c>FOR UPDATE SKIP LOCKED</c> on PostgreSQL, so two workers never claim the same message; a claim is a lease that
/// expires when its worker dies (the message is claimed again after a restart).
/// </summary>
/// <param name="factory">The context factory.</param>
internal sealed class OutboxStore(IDbContextFactory<NotificationsDbContext> factory)
{
    /// <summary>Stores a request and its messages atomically.</summary>
    /// <returns><see langword="false"/> when a request with this id is stored already.</returns>
    public async Task<bool> EnqueueAsync(RequestRecord request, IReadOnlyList<MessageRecord> messages, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Requests.Add(request);
        db.Messages.AddRange(messages);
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
    /// and messages whose claim lease expired (their worker stopped).
    /// </summary>
    public async Task<IReadOnlyList<MessageRecord>> ClaimAsync(string instance, DateTimeOffset now, int batch, TimeSpan lease, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var until = now + lease;
        if (db.IsPostgres)
        {
            return await db.Messages.FromSqlInterpolated($"""
                UPDATE wp_notifications.messages SET status = {(short)MessageStatus.Sending}, claimed_until = {until}, updated_at = {now}
                WHERE id IN (
                  SELECT id FROM wp_notifications.messages
                  WHERE channel_instance = {instance}
                    AND ((status = {(short)MessageStatus.Queued} AND next_attempt_at <= {now}) OR (status = {(short)MessageStatus.Sending} AND claimed_until < {now}))
                  ORDER BY priority DESC, next_attempt_at, created_at
                  LIMIT {batch}
                  FOR UPDATE SKIP LOCKED)
                RETURNING *
                """).AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        }

        // Other providers (unit tests): the same selection, claimed one by one with a conditional update.
        var queued = (short)MessageStatus.Queued;
        var sending = (short)MessageStatus.Sending;
        var candidates = await db.Messages.AsNoTracking()
            .Where(m => m.ChannelInstance == instance && ((m.Status == queued && m.NextAttemptAt <= now) || (m.Status == sending && m.ClaimedUntil < now)))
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

    /// <summary>Records the outcome of an attempt.</summary>
    public async Task CompleteAsync(Guid id, MessageStatus status, int attempts, DateTimeOffset? nextAttemptAt, string? providerMessageId, string? error,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Messages.Where(m => m.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Status, (short)status)
            .SetProperty(m => m.Attempts, attempts)
            .SetProperty(m => m.NextAttemptAt, nextAttemptAt)
            .SetProperty(m => m.ClaimedUntil, (DateTimeOffset?)null)
            .SetProperty(m => m.ProviderMessageId, providerMessageId)
            .SetProperty(m => m.Error, error)
            .SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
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
        return await db.Messages.Where(m => m.Id == id && m.Status == dead).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Status, (short)MessageStatus.Queued)
            .SetProperty(m => m.Attempts, 0)
            .SetProperty(m => m.NextAttemptAt, now)
            .SetProperty(m => m.Error, (string?)null)
            .SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false) == 1;
    }

    /// <summary>Deletes a dead letter.</summary>
    public async Task<bool> DiscardAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var dead = (short)MessageStatus.DeadLetter;
        return await db.Messages.Where(m => m.Id == id && m.Status == dead).ExecuteDeleteAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>Marks the message of a provider id delivered (provider callback).</summary>
    public async Task<MessageRecord?> MarkDeliveredAsync(string providerMessageId, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var message = await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.ProviderMessageId == providerMessageId, ct).ConfigureAwait(false);
        if (message is null || message.Status == (short)MessageStatus.Delivered)
        {
            return null;
        }

        await db.Messages.Where(m => m.Id == message.Id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Status, (short)MessageStatus.Delivered).SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
        message.Status = (short)MessageStatus.Delivered;
        return message;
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

    /// <summary>Deletes messages and requests created before the instant (retention).</summary>
    public async Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var queued = (short)MessageStatus.Queued;
        var sending = (short)MessageStatus.Sending;
        var count = await db.Messages.Where(m => m.CreatedAt < before && m.Status != queued && m.Status != sending).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.Requests.Where(r => r.CreatedAt < before && !db.Messages.Any(m => m.RequestId == r.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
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
