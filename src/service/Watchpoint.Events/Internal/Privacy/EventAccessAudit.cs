using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Events.Internal.Privacy;

/// <summary>
/// Who looked at the personal data of the journal, and who took events out of it (spec EVT §7.2). Looking is the question for one person, or one event opened
/// with its personal fields readable: once an hour for each reader and person or event, whatever node answers. Nobody waits for that entry.
/// </summary>
internal sealed class EventAccessAudit(TimeProvider time, ILogger<EventAccessAudit> logger, IAuditSink? sink = null, IAuditActors? actors = null) : IAuditQueueStatistics, IAsyncDisposable
{
    private const string Viewed = "privacy.personalDataViewed";
    private readonly AuditOutbox _outbox = new(sink, time, ex => EventsLog.ViewNotAudited(logger, ex), (action, lost) => EventsLog.ViewsLost(logger, action, lost));
    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _written = [];
    private long _hour;

    /// <inheritdoc />
    public AuditQueueBacklog Read() => _outbox.Read();

    /// <summary>Who asks now, for what is written when the request is over.</summary>
    public AuditActor ActorOf(UserId user) => actors.Of(user.Value);

    /// <summary>A reader asked for the events of a person and got some.</summary>
    public void PersonViewed(UserId reader, string person) => View(reader, "person:" + person, [], new JsonObject { ["personRef"] = person });

    /// <summary>A reader opened an event.</summary>
    public void EventViewed(UserId reader, JournalEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!e.Masked && e.PersonalDataFields.Any(e.Payload.ContainsKey))
        {
            View(reader, "event:" + e.Id.ToString("N"), [new AuditObjectRef("event", e.Id)], new JsonObject { ["kind"] = e.Kind });
        }
    }

    /// <summary>An export ended. Nothing is handed out before this is written.</summary>
    public async Task ExportedAsync(AuditActor actor, EventQuery query, string format, int? rows, string? error)
    {
        if (sink is null)
        {
            return;
        }

        // Which filters, and not their values: a text that is searched for can be a name.
        (string Name, bool Used)[] known =
        [
            ("category", query.Categories is not null), ("kind", query.Kinds is not null), ("minSeverity", query.MinSeverity is not null), ("text", !string.IsNullOrEmpty(query.Text)),
            ("alarms", query.IncludeAlarmActivity), ("commands", query.IncludeCommandActivity),
        ];
        var filters = known.Where(f => f.Used).Select(f => f.Name).ToArray();
        var details = JsonSerializer.SerializeToElement(new { from = query.From, to = query.To, format, rows, filters, personalData = query.SeesPersonalData, code = error });
        await sink.WriteAsync(
            new AuditRecord(new AuditAction("privacy.eventsExported"), error is null ? AuditOutcome.Success : AuditOutcome.Failure, actor, [], null, details, AuditSeverity.Sensitive),
            CancellationToken.None).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _outbox.DisposeAsync();

    private void View(UserId reader, string what, IReadOnlyList<AuditObjectRef> objects, JsonObject details)
    {
        if (!_outbox.IsActive)
        {
            return;
        }

        var now = time.GetUtcNow();
        var hour = now.UtcTicks / TimeSpan.TicksPerHour;

        // The same on every node: what two of them write is stored once.
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{Viewed}:{reader.Value:N}:{hour}:{what}"))[..16]);
        lock (_gate)
        {
            if (hour != _hour)
            {
                _written.Clear();
                _hour = hour;
            }

            if (!_written.Add(id))
            {
                return;
            }
        }

        _outbox.Add(new AuditRecord(new AuditAction(Viewed), AuditOutcome.Success, ActorOf(reader), objects, null, JsonSerializer.SerializeToElement(details), AuditSeverity.Normal, null, now, id));
    }
}
