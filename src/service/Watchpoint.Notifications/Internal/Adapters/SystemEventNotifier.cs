using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Model.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Notifications.Internal.Adapters;

/// <summary>A rule that turns system events into notifications (setting <c>Notifications:SystemEvents</c>).</summary>
internal sealed class SystemEventRule
{
    /// <summary>Gets or sets the kinds; a trailing <c>*</c> matches a prefix (<c>health.*</c>).</summary>
    public IList<string> Kinds { get; set; } = [];

    /// <summary>Gets or sets the least severe severity notified.</summary>
    public Severity MinSeverity { get; set; } = Severity.Warning;

    /// <summary>Gets or sets the user groups notified.</summary>
    public IList<Guid> Groups { get; set; } = [];

    /// <summary>Gets or sets the external contacts notified.</summary>
    public IList<Guid> Contacts { get; set; } = [];

    /// <summary>Gets or sets the channels (none: each recipient's preferred channels).</summary>
    public IList<ChannelKind>? Channels { get; set; }

    public bool Matches(string kind, Severity severity) =>
        severity >= MinSeverity && Kinds.Any(k => k.EndsWith('*') ? kind.StartsWith(k[..^1], StringComparison.Ordinal) : k == kind);
}

/// <summary>The system event rules.</summary>
internal sealed class SystemEventOptions
{
    public const string Section = "Notifications:SystemEvents";

    public IList<SystemEventRule> Rules { get; set; } = [];
}

/// <summary>
/// Notifications from system events (spec NOT §1): maintenance events go to the period's notify group (reminders also to the initiator,
/// MNT §5); other events (health, quota, modem…) follow the configured rules, at most once per kind and subject in the deduplication window
/// (the related entity, and the payload fields the event declares as its subject).
/// </summary>
internal sealed class SystemEventNotifier(
    INotificationService notifications,
    IOptions<SystemEventOptions> rules,
    TimeProvider time,
    ILogger<SystemEventNotifier> logger,
    ISystemEventCatalogue? catalogue = null,
    IMaintenanceStatus? maintenance = null)
{
    private readonly ConcurrentDictionary<Guid, MaintenancePeriod> _periods = new();
    private bool _subscribed;

    /// <summary>Starts remembering maintenance periods (an ended period is no longer active when its event arrives).</summary>
    public void Start()
    {
        if (maintenance is null || _subscribed)
        {
            return;
        }

        _subscribed = true;
        foreach (var period in maintenance.Active)
        {
            _periods[period.Id] = period;
        }

        maintenance.Changed += change => _periods[change.Period.Id] = change.Period;
    }

    /// <summary>Handles a published system event; never throws.</summary>
    public async Task HandleAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? related, CancellationToken ct)
    {
        try
        {
            foreach (var request in Requests(kind, payload, related))
            {
                await notifications.SendAsync(request, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            NotificationsLog.HookFailed(logger, ex, "system-events");
        }
    }

    /// <summary>The requests of a system event.</summary>
    public IEnumerable<NotificationRequest> Requests(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? related)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(payload);
        if (kind.StartsWith("maintenance.", StringComparison.Ordinal))
        {
            if (Maintenance(kind, payload) is { } request)
            {
                yield return request;
            }

            yield break;
        }

        var definition = catalogue?.Find(kind);
        var severity = definition?.Severity ?? Severity.Normal;
        var subject = Subject(definition, payload);
        foreach (var rule in rules.Value.Rules.Where(r => r.Matches(kind, severity)))
        {
            var recipients = rule.Groups.Select(g => (RecipientRef)new RecipientRef.Group(UserGroupId.From(g)))
                .Concat(rule.Contacts.Select(c => new RecipientRef.Contact(new ContactId(c)))).ToList();
            if (recipients.Count == 0)
            {
                continue;
            }

            // No right of a recipient is asked here, so nothing personal leaves the node; what a kind nobody declared carries is not known (MOD §4.6).
            var text = definition is null ? string.Empty : string.Join(", ", payload.Where(p => !definition.PersonalDataFields.Contains(p.Key, StringComparer.Ordinal)).Select(p => p.Key + ": " + Text(p.Value)));
            var model = new JsonObject
            {
                ["event"] = new JsonObject
                {
                    ["kind"] = kind,
                    ["title"] = definition?.Title ?? kind,
                    ["severity"] = severity.ToString().ToLowerInvariant(),
                    ["text"] = text,
                    ["at"] = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
                },
            };
            yield return new NotificationRequest(NotificationKind.SystemEvent, recipients, rule.Channels?.ToList(), null, NotificationsJson.Element(model),
                severity >= Severity.Fault ? NotificationPriority.High : NotificationPriority.Normal,
                new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Events"), Category: kind),
                DeduplicationKey: $"sys:{kind}:{related}:{subject}:{rules.Value.Rules.IndexOf(rule)}");
        }
    }

    /// <summary>
    /// The subject of an event for its deduplication key: a hash of the values of its subject fields, so that a long value fits and no personal
    /// data is stored with the request.
    /// </summary>
    private static string Subject(SystemEventDefinition? definition, IReadOnlyDictionary<string, WpValue> payload)
    {
        if (definition is not { SubjectFields.Count: > 0 })
        {
            return string.Empty;
        }

        var values = new JsonArray([.. definition.SubjectFields.Select(f => payload.TryGetValue(f, out var value) ? JsonValue.Create(Text(value)) : null)]);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(values.ToJsonString())).AsSpan(0, 16));
    }

    private NotificationRequest? Maintenance(string kind, IReadOnlyDictionary<string, WpValue> payload)
    {
        var id = payload.TryGetValue("id", out var v) && Guid.TryParse(Text(v), out var g) ? g : (Guid?)null;
        var period = id is { } pid ? _periods.GetValueOrDefault(pid) ?? maintenance?.Active.FirstOrDefault(p => p.Id == pid)
            : kind == "maintenance.started" ? maintenance?.Active.OrderByDescending(p => p.StartedAt).FirstOrDefault() : null;
        if (period is null)
        {
            return null;
        }

        var notificationKind = kind switch
        {
            "maintenance.started" => NotificationKind.MaintenanceStarted,
            "maintenance.reminder" => NotificationKind.MaintenanceReminder,
            "maintenance.ended" => NotificationKind.MaintenanceEnded,
            _ => (NotificationKind?)null,
        };
        if (notificationKind is not { } nk)
        {
            return null;
        }

        var recipients = new List<RecipientRef>();
        if (period.NotifyGroup is { } group)
        {
            recipients.Add(new RecipientRef.Group(group));
        }

        if (nk == NotificationKind.MaintenanceReminder)
        {
            recipients.Add(new RecipientRef.User(period.StartedBy));
        }

        if (recipients.Count == 0)
        {
            return null;
        }

        var data = new JsonObject
        {
            ["id"] = period.Id.ToString(),
            ["reason"] = period.Reason,
            [RecipientNames.StartedById] = period.StartedBy.Value, // Names are for the recipient to see or not: RecipientNames puts them in.
            ["startedAt"] = period.StartedAt.ToString("O", CultureInfo.InvariantCulture),
            ["expectedEnd"] = period.ExpectedEnd.ToString("O", CultureInfo.InvariantCulture),
        };
        if (!period.Scope.WholeSite)
        {
            data[RecipientNames.LocationIds] = new JsonArray([.. (period.Scope.Locations ?? []).Select(l => (JsonNode?)JsonValue.Create(l.Value))]);
        }

        if (payload.TryGetValue("minutesLeft", out var minutes))
        {
            data["minutesLeft"] = int.TryParse(Text(minutes), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 0;
        }

        if (period.EndedAt is { } ended)
        {
            data["endedAt"] = ended.ToString("O", CultureInfo.InvariantCulture);
            data["endReason"] = period.EndReason?.ToString();
        }

        var minutesKey = data["minutesLeft"]?.ToJsonString() ?? string.Empty;
        return new NotificationRequest(nk, recipients, null, null, NotificationsJson.Element(new JsonObject { ["maintenance"] = data }), NotificationPriority.High,
            new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Maintenance", period.StartedBy)),
            DeduplicationKey: $"{kind}:{period.Id}:{minutesKey}");
    }

    private static string Text(WpValue value) => value.Kind switch
    {
        WpValueKind.String => value.AsString(),
        WpValueKind.Int => value.AsInt().ToString(CultureInfo.InvariantCulture),
        WpValueKind.Bool => value.AsBool() ? "true" : "false",
        _ => value.ToString() ?? string.Empty,
    };
}

/// <summary>
/// Publishes system events as before, then hands them to the <see cref="SystemEventNotifier"/> (decorator of EVT's publisher). The notifier
/// is resolved at the first event, not when the publisher is built: the notifier needs the router, which needs the user directory, which
/// itself needs this publisher (a construction cycle that deadlocks the container).
/// </summary>
internal sealed class NotifyingSystemEventPublisher(ISystemEventPublisher inner, Func<SystemEventNotifier> notifier) : ISystemEventPublisher
{
    private readonly Lazy<SystemEventNotifier> _notifier = new(notifier);

    public NotifyingSystemEventPublisher(ISystemEventPublisher inner, SystemEventNotifier notifier)
        : this(inner, () => notifier)
    {
    }

    public async ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
    {
        await inner.PublishAsync(kind, payload, relatedEntity, origin, ct).ConfigureAwait(false);
        await _notifier.Value.HandleAsync(kind, payload, relatedEntity, ct).ConfigureAwait(false);
    }

    public async ValueTask PublishAsync(
        Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
    {
        await inner.PublishAsync(eventId, kind, payload, relatedEntity, origin, ct).ConfigureAwait(false);
        await _notifier.Value.HandleAsync(kind, payload, relatedEntity, ct).ConfigureAwait(false);
    }
}

/// <summary>The same for the events of scripts.</summary>
internal sealed class NotifyingScriptEvents(IScriptEvents inner, Func<SystemEventNotifier> notifier) : IScriptEvents
{
    private readonly Lazy<SystemEventNotifier> _notifier = new(notifier);

    public async ValueTask EmitAsync(Guid eventId, SystemEventDefinition definition, IReadOnlyDictionary<string, WpValue> payload, ScriptCause cause, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        await inner.EmitAsync(eventId, definition, payload, cause, ct).ConfigureAwait(false);
        await _notifier.Value.HandleAsync(definition.Kind, payload, null, ct).ConfigureAwait(false);
    }
}
