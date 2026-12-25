using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Rosters;

/// <summary>Who a roster calls for a request.</summary>
/// <param name="Turns">Who is called, turn by turn; the last one is the fallback.</param>
/// <param name="Step">The time between two turns; <see langword="null"/>: the later turns are only for when nobody of the first can be reached.</param>
/// <param name="Origin">The first request of the calls.</param>
internal sealed record RosterPlan(IReadOnlyList<IReadOnlyList<RecipientRef>> Turns, TimeSpan? Step, Guid? Origin = null);

/// <summary>
/// The later calls of a roster (spec NOT §10). The next call is a row, stored with the messages of the one before, so no node has to stay up for it.
/// Every node looks for calls that are due; the id of the row is the id of the request, so a call is made once. An alarm that somebody
/// acknowledged, closed or shelved meanwhile needs no further call. A call is made before its time when every message of the one before failed for good.
/// </summary>
internal sealed class RosterCalls(OutboxStore outbox, NotificationRouter router, UnreachedReport unreached, TimeProvider time, ILogger<RosterCalls> logger, IAlarmQuery? alarms = null, NotificationsReady? ready = null)
    : BackgroundService
{
    public static readonly TimeSpan DefaultStep = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinStep = TimeSpan.FromMinutes(1);

    /// <summary>Well below the 24 hours for which a closed alarm is still known (ALM §8).</summary>
    public static readonly TimeSpan MaxStep = TimeSpan.FromHours(4);

    private const int Batch = 200;

    private static readonly TimeSpan _poll = TimeSpan.FromSeconds(10);

    /// <summary>How long a call waits for a node that does not know the alarm yet (it starts). Then it is made: once too often rather than never.</summary>
    private static readonly TimeSpan _unknownFor = TimeSpan.FromMinutes(5);

    /// <summary>How long a call that fails is tried again before it is said that nobody was reached.</summary>
    private static readonly TimeSpan _tryFor = TimeSpan.FromHours(1);

    /// <summary>The row of the next call; without a step it is only made when nobody of this one is reached.</summary>
    public static RosterCallRecord Next(Guid origin, Guid after, AlarmId alarm, DateTimeOffset now, TimeSpan? step, IReadOnlyList<ChannelKind>? channels, IReadOnlyList<string> people, IReadOnlyList<IReadOnlyList<RecipientRef>> turns) => new()
    {
        Id = Guid.CreateVersion7(),
        RequestId = origin,
        AfterId = after,
        AlarmId = alarm.Value,
        DueAt = now + step,
        StepSeconds = (int)(step?.TotalSeconds ?? 0),
        People = NotificationsJson.Serialize(people.ToList()),
        Channels = channels is null ? null : NotificationsJson.Serialize(channels.ToList()),
        Turns = NotificationsJson.Serialize(turns.Select(t => t.Select(RecipientDocument.Of).ToList()).ToList()),
    };

    /// <summary>Makes the calls that are due.</summary>
    /// <returns>How many were due.</returns>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await outbox.SettleCallsAsync(now, Batch, ct).ConfigureAwait(false);
        var due = await outbox.DueCallsAsync(now, Batch, ct).ConfigureAwait(false);
        foreach (var call in due)
        {
            try
            {
                if (Needed(call, now) is not { } needed)
                {
                    continue;
                }

                if (needed)
                {
                    await MakeAsync(call, ct).ConfigureAwait(false);
                }

                await outbox.RemoveCallAsync(call.Id, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The others must not wait for this one; it stays and is tried again, but not for ever.
                NotificationsLog.RosterCallFailed(logger, ex, call.AlarmId);
                if (now - call.DueAt > _tryFor)
                {
                    await outbox.RemoveCallAsync(call.Id, ct).ConfigureAwait(false);
                    await unreached.PostAsync(AlarmId.From(call.AlarmId), null, UnreachedReport.NotDelivered, ct).ConfigureAwait(false);
                }
            }
        }

        return due.Count;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await (ready?.WaitAsync(stoppingToken) ?? Task.CompletedTask).ConfigureAwait(false);
            using var timer = new PeriodicTimer(_poll, time);
            do
            {
                try
                {
                    await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    NotificationsLog.WorkerFailed(logger, ex, "roster calls");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
    }

    /// <summary>Whether the call is still needed; <see langword="null"/> when that cannot be said yet.</summary>
    private bool? Needed(RosterCallRecord call, DateTimeOffset now) =>
        alarms is not null && alarms.Get(AlarmId.From(call.AlarmId)).TryGetValue(out var alarm, out _)
            ? alarm.AcknowledgedAt is null && alarm.State is not (AlarmState.Acknowledged or AlarmState.Closed or AlarmState.Shelved)
            : now - call.DueAt > _unknownFor ? true : null;

    private async Task MakeAsync(RosterCallRecord call, CancellationToken ct)
    {
        if (await outbox.GetRequestAsync(call.RequestId, ct).ConfigureAwait(false) is not { } origin)
        {
            return;
        }

        using var model = JsonDocument.Parse(origin.Model);
        IReadOnlyList<IReadOnlyList<RecipientRef>> turns =
            [.. NotificationsJson.Deserialize<List<List<RecipientDocument>>>(call.Turns)!.Select(t => (IReadOnlyList<RecipientRef>)[.. t.Select(r => r.ToRef()).OfType<RecipientRef>()])];
        var request = new NotificationRequest(new NotificationKind(origin.Kind), [], call.Channels is null ? null : NotificationsJson.Deserialize<List<ChannelKind>>(call.Channels),
            origin.TemplateKey, model.RootElement.Clone(), (NotificationPriority)origin.Priority, NotificationsJson.Deserialize<NotificationContext>(origin.Context)!,
            Id: call.Id, Maintenance: new MaintenanceAtCause(null));
        var sent = await router.SendAsync(request, new RosterPlan(turns, call.StepSeconds > 0 ? TimeSpan.FromSeconds(call.StepSeconds) : null, call.RequestId), ct).ConfigureAwait(false);
        if (!sent.TryGetValue(out _, out var error))
        {
            throw new InvalidOperationException(error.Code.Value);
        }
    }
}
