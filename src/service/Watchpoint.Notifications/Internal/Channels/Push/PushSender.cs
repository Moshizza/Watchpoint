using Microsoft.EntityFrameworkCore;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Channels.Push;

/// <summary>
/// Hands messages over to the push relay, one for each phone of the user (spec PSH §4.5). Nothing waits for it: a phone that did not get its message is
/// told again in the background for as long as the message is of use, and the message itself has failed at once, so that the next channel and the next
/// call of a roster begin.
/// </summary>
internal sealed class PushSender(IDbContextFactory<NotificationsDbContext> factory, PushSite site, PushPhones phones, OutboxStore outbox, AlarmTimeline timeline, Func<string> siteName, TimeProvider time)
{
    /// <summary>How long telling the relay about pending phones may hold up the messages.</summary>
    private static readonly TimeSpan _telling = TimeSpan.FromSeconds(10);

    /// <summary>Longer than one round takes: for so long no other node repeats the same.</summary>
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan[] _pauses = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];

    /// <summary>Sends messages to all phones of their users.</summary>
    /// <param name="messages">The messages; the address of each is the id of a user.</param>
    /// <param name="detailed">Whether the locked screen may show what they say.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome of each: sent when one phone got it.</returns>
    public async Task<IReadOnlyList<DeliveryResult>> SendAsync(IReadOnlyList<ChannelMessage> messages, bool detailed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var users = messages.Select(m => Guid.TryParse(m.Address, out var user) ? user : Guid.Empty).ToHashSet();
        List<PushPhoneRecord> known;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            known = await db.PushPhones.AsNoTracking().Where(p => users.Contains(p.UserId)).ToListAsync(ct).ConfigureAwait(false);
        }

        var now = time.GetUtcNow();
        var all = messages.SelectMany(m => known.Where(p => p.UserId.ToString() == m.Address).Select(p => new Parcel(m, p, now + PushMessage.UseFor(m.Kind)))).ToList();
        await HandOverAsync(all, detailed, ct).ConfigureAwait(false);

        var results = new List<DeliveryResult>();
        var again = new List<Parcel>();
        foreach (var message in messages)
        {
            var own = all.Where(p => p.Message == message).ToList();
            var sent = own.Exists(p => p.Error is null);
            results.Add(own.Count == 0 ? DeliveryResult.Permanent(NotificationErrors.RecipientNoAddress) : sent ? DeliveryResult.Sent() : DeliveryResult.Permanent(own[0].Error!));

            // A test is not repeated, and a message about the licence that reached no phone is tried again as a whole (NOT §7).
            if (message.Kind is { } kind && (sent || !kind.IsLicence))
            {
                again.AddRange(own.Where(p => p.Again));
            }
        }

        if (again.Count > 0)
        {
            await using var db = await factory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            foreach (var parcel in again)
            {
                var (message, phone) = (parcel.Message.MessageId, parcel.Phone.Id);
                if (!await db.PushRepeats.AnyAsync(r => r.MessageId == message && r.PhoneId == phone, CancellationToken.None).ConfigureAwait(false))
                {
                    db.PushRepeats.Add(new PushRepeatRecord { MessageId = message, PhoneId = phone, Until = parcel.Until, NextAt = now + _pauses[0], Detailed = detailed });
                }
            }

            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return results;
    }

    /// <summary>Tells the phones again that did not get their message.</summary>
    public async Task RepeatAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await db.PushRepeats.Where(r => r.Until <= now).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var due = await db.PushRepeats.AsNoTracking().Where(r => r.NextAt <= now).OrderBy(r => r.NextAt).Take(PushPhones.PerCall).ToListAsync(ct).ConfigureAwait(false);
        var mine = new List<PushRepeatRecord>();
        foreach (var repeat in due)
        {
            if (await db.PushRepeats.Where(r => r.MessageId == repeat.MessageId && r.PhoneId == repeat.PhoneId && r.Attempts == repeat.Attempts && r.NextAt <= now)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Attempts, repeat.Attempts + 1).SetProperty(r => r.NextAt, now + _lease), ct).ConfigureAwait(false) == 1)
            {
                mine.Add(repeat);
            }
        }

        if (mine.Count == 0)
        {
            return;
        }

        var (messageIds, phoneIds) = (mine.ConvertAll(r => r.MessageId), mine.ConvertAll(r => r.PhoneId));
        var messages = await db.Messages.AsNoTracking().Where(m => messageIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct).ConfigureAwait(false);
        var known = await db.PushPhones.AsNoTracking().Where(p => phoneIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        foreach (var some in mine.GroupBy(r => r.Detailed))
        {
            var parcels = new List<(PushRepeatRecord Repeat, Parcel Parcel)>();
            foreach (var repeat in some)
            {
                // The phone may be somebody else's by now.
                if (messages.TryGetValue(repeat.MessageId, out var message) && known.TryGetValue(repeat.PhoneId, out var phone) && phone.UserId.ToString() == message.Address)
                {
                    parcels.Add((repeat, new Parcel(DeliveryWorker.ToChannelMessage(message), phone, repeat.Until)));
                }
                else
                {
                    await EndAsync(db, repeat).ConfigureAwait(false);
                }
            }

            await HandOverAsync(parcels.ConvertAll(p => p.Parcel), some.Key, ct).ConfigureAwait(false);
            foreach (var (repeat, parcel) in parcels)
            {
                if (parcel.Again)
                {
                    var next = time.GetUtcNow() + _pauses[Math.Min(repeat.Attempts + 1, _pauses.Length - 1)];
                    await db.PushRepeats.Where(r => r.MessageId == repeat.MessageId && r.PhoneId == repeat.PhoneId).ExecuteUpdateAsync(s => s.SetProperty(r => r.NextAt, next), CancellationToken.None)
                        .ConfigureAwait(false);
                    continue;
                }

                await EndAsync(db, repeat).ConfigureAwait(false);
                if (parcel.Error is null && await outbox.MarkSentLateAsync(repeat.MessageId, time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false) is { Count: > 0 } late)
                {
                    await timeline.PostManyAsync(late, MessageStatus.Sent, null, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    private static Task<int> EndAsync(NotificationsDbContext db, PushRepeatRecord repeat) =>
        db.PushRepeats.Where(r => r.MessageId == repeat.MessageId && r.PhoneId == repeat.PhoneId).ExecuteDeleteAsync(CancellationToken.None);

    private async Task HandOverAsync(List<Parcel> parcels, bool detailed, CancellationToken ct)
    {
        if (await ClosedAsync(parcels, ct).ConfigureAwait(false))
        {
            return;
        }

        // A message does not wait for the pause of a pending phone.
        await TellAsync(parcels.Where(p => p.Phone.RelayToken is null), ct).ConfigureAwait(false);
        var ready = parcels.Where(p => p.Phone.RelayToken is not null).ToList();
        await AskAsync(ready, detailed, ct).ConfigureAwait(false);

        // What the relay does not know any more, it is told, and gets again, once.
        var unknown = ready.Where(p => p.Unknown).ToList();
        if (unknown.Count > 0)
        {
            await phones.ForgetTokensAsync([.. unknown.Select(p => p.Phone.RelayToken!).Distinct()], ct).ConfigureAwait(false);
            unknown.ForEach(p => p.Phone.RelayToken = null);
            await TellAsync(unknown, ct).ConfigureAwait(false);
            await AskAsync(unknown.Where(p => p.Phone.RelayToken is not null).ToList(), detailed, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// While the relay cannot be reached, or refuses the site, nobody waits for it: the messages fail at once. <see cref="PushKeeper"/> looks when that ends,
    /// and repeats them.
    /// </summary>
    private async Task<bool> ClosedAsync(IReadOnlyCollection<Parcel> parcels, CancellationToken ct)
    {
        var now = await site.GetAsync(ct).ConfigureAwait(false);
        if (now is { Problem: null })
        {
            return false;
        }

        foreach (var parcel in parcels)
        {
            parcel.Fails(now?.Problem ?? NotificationErrors.PushNotRegistered, again: true);
        }

        return true;
    }

    /// <summary>Tells the relay about phones that it does not know.</summary>
    private async Task TellAsync(IEnumerable<Parcel> parcels, CancellationToken ct)
    {
        var pending = parcels.Select(p => p.Phone).DistinctBy(p => p.Id).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(_telling, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        foreach (var phone in pending)
        {
            try
            {
                var told = await phones.TellAsync(phone.Id, limit.Token).ConfigureAwait(false);
                phone.RelayToken = told.IsSuccess ? told.Value : null;
                if (!told.IsSuccess && await ClosedAsync([], ct).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task AskAsync(List<Parcel> parcels, bool detailed, CancellationToken ct)
    {
        var ready = new List<(Parcel Parcel, PushCallMessage Message)>();
        var secrets = new Dictionary<Guid, PhoneSecret?>();
        foreach (var parcel in parcels)
        {
            var phone = parcel.Phone;
            if (!secrets.TryGetValue(phone.Id, out var secret))
            {
                secrets[phone.Id] = secret = await phones.ReadAsync(phone, ct).ConfigureAwait(false);
            }

            if (secret is null)
            {
                parcel.Fails(NotificationErrors.PushNoKey, again: true);
                continue;
            }

            var (message, now) = (parcel.Message, time.GetUtcNow());
            var id = PushMessage.Id(message.MessageId, phone.Id);
            ready.Add((parcel, new PushCallMessage(id, phone.RelayToken!, PushMessage.RelayKind(message.Kind), PushMessage.RelayPriority(message.Priority),
                Math.Max(0, (int)(parcel.Until - now).TotalSeconds), PushMessage.CollapseKey(message, secret.Key),
                PushMessage.Seal(PushMessage.Text(message, siteName(), detailed, now), secret.Key, phone.Id, id))));
        }

        foreach (var some in ready.Chunk(PushPhones.PerCall))
        {
            if (await ClosedAsync([.. some.Select(p => p.Parcel)], ct).ConfigureAwait(false))
            {
                continue;
            }

            var asked = await site.AskAsync<PushCall, PushAnswer>("/v1/push", new PushCall([.. some.Select(p => p.Message)]), ct).ConfigureAwait(false);
            if (!asked.TryGetValue(out var answer, out var error) || answer.Results is not { } results || results.Count != some.Length)
            {
                var code = error is null || error.Code.Value == NotificationErrors.PushPhoneInvalid ? NotificationErrors.PushNotHandedOver : error.Code.Value;
                Array.ForEach(some, p => p.Parcel.Fails(code, again: true));
                continue;
            }

            for (var i = 0; i < some.Length; i++)
            {
                await TakeAsync(some[i].Parcel, results[i]?.Result, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task TakeAsync(Parcel parcel, string? result, CancellationToken ct)
    {
        switch (result)
        {
            case "sent":
                parcel.Arrived();
                break;
            case "throttled":
                parcel.Fails(NotificationErrors.PushThrottled, again: false);
                await site.NoteThrottledAsync(ct).ConfigureAwait(false);
                break;
            case "invalidToken":
                parcel.Fails(NotificationErrors.PushPhoneGone, again: false);
                var token = parcel.Phone.RelayToken;
                await phones.RemoveAsync(p => p.Where(x => x.Id == parcel.Phone.Id && x.RelayToken == token), atRelay: false, ct).ConfigureAwait(false);
                break;
            case "unknownToken":
                parcel.Fails(NotificationErrors.PushPending, again: true);
                parcel.Unknown = true;
                break;
            case "tooLong":
                parcel.Fails(NotificationErrors.PushNotHandedOver, again: false);
                break;
            default:
                parcel.Fails(NotificationErrors.PushNotHandedOver, again: true);
                break;
        }
    }

    /// <summary>One message for one phone. Until somebody says otherwise it is pending.</summary>
    private sealed class Parcel(ChannelMessage message, PushPhoneRecord phone, DateTimeOffset until)
    {
        public ChannelMessage Message => message;

        public PushPhoneRecord Phone => phone;

        public DateTimeOffset Until => until;

        public string? Error { get; private set; } = NotificationErrors.PushPending;

        public bool Again { get; private set; } = true;

        public bool Unknown { get; set; }

        public void Arrived() => (Error, Again, Unknown) = (null, false, false);

        public void Fails(string error, bool again) => (Error, Again, Unknown) = (error, again, false);
    }
}
