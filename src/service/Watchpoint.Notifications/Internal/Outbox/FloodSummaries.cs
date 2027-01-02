using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// Turns the alarm messages that wait for one address into one summary (spec NOT §11), when the window of the flood ends or the quota has room.
/// Any node does it: the summary, its place in the quota and the messages it stands for are stored in one transaction, which only one node wins. The
/// messages then follow the summary: sent, delivered or failed with it.
/// </summary>
internal sealed class FloodSummaries(
    IDbContextFactory<NotificationsDbContext> factory,
    NotificationConfigStore config,
    MessageFactory messages,
    QuotaGate gate,
    AlarmTimeline timeline,
    TimeProvider time,
    ILogger<FloodSummaries> logger)
{
    /// <summary>The alarms named in a summary; the others are counted.</summary>
    public const int Named = 5;

    private const int Addresses = 20, Most = 5000;

    private static readonly string[] _bands = ["critical", "high", "medium", "low", "info"];

    /// <summary>Handles the addresses of an instance whose messages have waited long enough, the most urgent first.</summary>
    /// <returns>The number of messages queued.</returns>
    public async Task<int> RunOnceAsync(string instance, CancellationToken ct)
    {
        if (!(await config.GetAsync(ct).ConfigureAwait(false)).Channels.TryGetValue(instance, out var channel))
        {
            return 0;
        }

        var now = time.GetUtcNow();
        List<string> due;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            due = await db.Messages.AsNoTracking().Where(m => m.ChannelInstance == instance && m.Status == (short)MessageStatus.Held && m.NextAttemptAt <= now)
                .GroupBy(m => m.Address).OrderByDescending(g => g.Max(m => m.Priority)).ThenBy(g => g.Min(m => m.NextAttemptAt)).Select(g => g.Key)
                .Take(Addresses).ToListAsync(ct).ConfigureAwait(false);
        }

        var queued = 0;
        foreach (var address in due)
        {
            try
            {
                queued += await SummariseAsync(channel, address, now, ct).ConfigureAwait(false) ? 1 : 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // One address must not stop the others: it is tried again in a minute.
                NotificationsLog.SummaryFailed(logger, ex, instance);
                await PostponeAsync(instance, address, now.AddMinutes(1), null, now, ct).ConfigureAwait(false);
            }
        }

        return queued;
    }

    private async Task<bool> SummariseAsync(StoredChannel channel, string address, DateTimeOffset now, CancellationToken ct)
    {
        var instance = channel.Document.InstanceId;
        string? limit;
        List<MessageRecord> held;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            held = await db.Messages.AsNoTracking().Where(m => m.ChannelInstance == instance && m.Status == (short)MessageStatus.Held && m.Address == address)
                .OrderBy(m => m.CreatedAt).Take(Most).ToListAsync(ct).ConfigureAwait(false);
            if (held.Count == 0)
            {
                return false; // Another node was faster.
            }

            var (request, summary) = held.Count == 1 ? (null, null) : await BuildAsync(db, channel, held, now, ct).ConfigureAwait(false);
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            limit = await QuotaGate.TakeQuotaAsync(db, channel.Document, address, critical: false, now, ct).ConfigureAwait(false);
            if (limit is null)
            {
                var ids = held.ConvertAll(m => m.Id);
                var mine = db.Messages.Where(m => ids.Contains(m.Id) && m.Status == (short)MessageStatus.Held);
                int taken;
                if (summary is null)
                {
                    // A single one goes as it is.
                    taken = await mine.ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.Status, (short)MessageStatus.Queued)
                        .SetProperty(m => m.NextAttemptAt, now)
                        .SetProperty(m => m.AdmittedAt, now)
                        .SetProperty(m => m.Error, (string?)null)
                        .SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
                }
                else
                {
                    db.Requests.Add(request!);
                    db.Messages.Add(summary);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    taken = await mine.ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.Status, (short)MessageStatus.Summarised)
                        .SetProperty(m => m.SummaryId, summary.Id)
                        .SetProperty(m => m.NextAttemptAt, (DateTimeOffset?)null)
                        .SetProperty(m => m.Error, (string?)null)
                        .SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
                }

                if (taken != held.Count)
                {
                    return false; // Another node took some of them: nothing of this is stored.
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return true;
            }
        }

        await gate.AnnounceAsync(instance, limit, critical: false, now, ct).ConfigureAwait(false);
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            // Who is on duty does not wait: the worker takes these one by one, and refuses them if there is still no room.
            await db.Messages.Where(m => m.ChannelInstance == instance && m.Status == (short)MessageStatus.Held && m.Address == address && m.OnDuty)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, (short)MessageStatus.Queued).SetProperty(m => m.NextAttemptAt, now).SetProperty(m => m.Error, QuotaGate.Quota)
                    .SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
        }

        await PostponeAsync(instance, address, QuotaGate.NextHour(now), QuotaGate.Quota, now, ct).ConfigureAwait(false);
        await timeline.PostManyAsync([.. held.Where(m => m.Error != QuotaGate.Quota && !m.OnDuty)], MessageStatus.Held, QuotaGate.Quota, ct).ConfigureAwait(false);
        return false;
    }

    private async Task PostponeAsync(string instance, string address, DateTimeOffset until, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Messages.Where(m => m.ChannelInstance == instance && m.Status == (short)MessageStatus.Held && m.Address == address)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.NextAttemptAt, until).SetProperty(m => m.Error, m => reason ?? m.Error).SetProperty(m => m.UpdatedAt, now), ct).ConfigureAwait(false);
    }

    private async Task<(RequestRecord Request, MessageRecord Summary)> BuildAsync(NotificationsDbContext db, StoredChannel channel, List<MessageRecord> held, DateTimeOffset now, CancellationToken ct)
    {
        // What each alarm said last.
        var last = held.GroupBy(m => m.AlarmId ?? m.Id).Select(g => g.Last()).ToList();
        var requestIds = last.ConvertAll(m => m.RequestId);
        var models = await db.Requests.AsNoTracking().Where(r => requestIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Model, ct).ConfigureAwait(false);
        var model = NotificationsJson.Element(Model(last, models, held[0].CreatedAt, held[^1].CreatedAt));
        var newest = held[^1];
        var priority = (NotificationPriority)held.Max(m => m.Priority);
        var context = new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Notifications"), Page: "/alarms");
        var kind = (ChannelKind)newest.Channel;
        var recipient = new ResolvedRecipient(string.Empty, newest.RecipientKind, newest.RecipientId, newest.RecipientLabel, null, false, null, false, null, newest.Culture, newest.TimeZone,
            [kind], null, null);
        var rendered = messages.Render(new NotificationRequest(NotificationKind.AlarmSummary, [], null, null, model, priority, context), recipient, kind, channel, await config.GetAsync(ct).ConfigureAwait(false))
            ?? throw new InvalidOperationException("No template for summaries.");
        var request = new RequestRecord
        {
            Id = Guid.CreateVersion7(),
            Kind = NotificationKind.AlarmSummary.Value,
            Model = model.GetRawText(),
            Priority = (short)priority,
            Context = NotificationsJson.Serialize(context),
            CreatedAt = now,
        };
        return (request, new MessageRecord
        {
            Id = Guid.CreateVersion7(),
            RequestId = request.Id,
            Kind = request.Kind,
            RecipientKind = newest.RecipientKind,
            RecipientId = newest.RecipientId,
            RecipientLabel = newest.RecipientLabel,
            Address = newest.Address,
            Channel = newest.Channel,
            ChannelInstance = newest.ChannelInstance,
            Culture = rendered.Culture,
            TimeZone = newest.TimeZone,
            QuietCalendar = newest.QuietCalendar,
            Subject = rendered.Subject,
            Body = rendered.Body,
            TextBody = rendered.TextBody,
            Priority = request.Priority,
            Status = (short)MessageStatus.Queued,
            NextAttemptAt = now,
            AdmittedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        });
    }

    private static JsonObject Model(List<MessageRecord> last, Dictionary<Guid, string> models, DateTimeOffset from, DateTimeOffset to)
    {
        var alarms = new List<(int Rank, string Band, string Title, string Source, string[] Path)>();
        foreach (var message in last)
        {
            using var model = JsonDocument.Parse(models.GetValueOrDefault(message.RequestId) ?? "{}");
            var band = Text(model.RootElement, "alarm", "priorityBand");
            var rank = Array.IndexOf(_bands, band);
            alarms.Add((rank < 0 ? _bands.Length : rank, band, Text(model.RootElement, "alarm", "title") is { Length: > 0 } title ? title : message.Subject ?? string.Empty,
                Text(model.RootElement, "source", "name"), Text(model.RootElement, "source", "locationPath").Split(" / ", StringSplitOptions.RemoveEmptyEntries)));
        }

        var summary = new JsonObject
        {
            ["count"] = alarms.Count,
            ["from"] = from.ToString("O", CultureInfo.InvariantCulture),
            ["to"] = to.ToString("O", CultureInfo.InvariantCulture),
            ["bands"] = new JsonArray([.. alarms.Where(a => a.Band.Length > 0).GroupBy(a => (a.Rank, a.Band)).OrderBy(g => g.Key.Rank)
                .Select(g => (JsonNode)new JsonObject { ["band"] = g.Key.Band, ["count"] = g.Count() })]),
            ["alarms"] = new JsonArray([.. alarms.OrderBy(a => a.Rank).Take(Named)
                .Select(a => (JsonNode)new JsonObject { ["title"] = a.Title, ["priorityBand"] = a.Band, ["source"] = a.Source })]),
        };

        // Only what they have in common, and only what there is.
        var common = alarms.Select(a => a.Path).Aggregate((a, b) => [.. a.Zip(b).TakeWhile(p => p.First == p.Second).Select(p => p.First)]);
        if (common.Length > 0)
        {
            summary["location"] = string.Join(" / ", common);
        }

        if (alarms.Count > Named)
        {
            summary["more"] = alarms.Count - Named;
        }

        if (last.Count(m => m.Kind == NotificationKind.AlarmResolved.Value || m.Kind == NotificationKind.AlarmClosed.Value) is > 0 and var over)
        {
            summary["over"] = over;
        }

        return new JsonObject { ["summary"] = summary };
    }

    private static string Text(JsonElement model, string of, string field) =>
        model.ValueKind == JsonValueKind.Object && model.TryGetProperty(of, out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty(field, out var v)
        && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;
}
