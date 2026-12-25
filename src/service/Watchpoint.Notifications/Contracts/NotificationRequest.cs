using System.Text.Json;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Notifications.Contracts;

/// <summary>Urgency of a notification; alarm priority bands map here (critical 1–99, high 100–299, normal 300–599, low 600+).</summary>
public enum NotificationPriority
{
    /// <summary>Low.</summary>
    Low,

    /// <summary>Normal.</summary>
    Normal,

    /// <summary>High.</summary>
    High,

    /// <summary>Critical: delivered during quiet hours and maintenance <c>CriticalOnly</c>; falls back to the next channel.</summary>
    Critical,
}

/// <summary>Who asked for a notification.</summary>
/// <param name="Module">The module, e.g. <c>Alarms</c>.</param>
/// <param name="User">The user, when a person or script acting for one asked.</param>
/// <param name="Configured">Whether the recipients come from configuration written by a configurator (alarm rules, maintenance, reports):
/// ad-hoc addresses are then allowed; requests from users and scripts need <c>config.notifications.edit</c> for them.</param>
public sealed record NotificationIssuer(string Module, UserId? User = null, bool Configured = true);

/// <summary>What a notification relates to (spec NOT §4).</summary>
/// <param name="CorrelationId">Correlation of the request (trace, automation run…).</param>
/// <param name="Issuer">Who asked.</param>
/// <param name="AlarmId">The alarm, for alarm kinds.</param>
/// <param name="DeviceId">The device concerned.</param>
/// <param name="LocationId">The location concerned.</param>
/// <param name="AlarmPartition">The partition of the alarm's source (timeline records).</param>
/// <param name="AlarmPriority">The alarm priority (1–1000), for the visibility check.</param>
/// <param name="Category">A category for subscription filters (e.g. a device type category or a system event family).</param>
/// <param name="DeviceType">The device type for subscription filters.</param>
/// <param name="Page">The page of the web client that its link opens, e.g. <c>/reports/runs/…</c>; the start page, or that of the alarm, when not given.</param>
public sealed record NotificationContext(
    Guid CorrelationId,
    NotificationIssuer Issuer,
    AlarmId? AlarmId = null,
    DeviceId? DeviceId = null,
    LocationId? LocationId = null,
    int? AlarmPartition = null,
    int? AlarmPriority = null,
    string? Category = null,
    string? DeviceType = null,
    string? Page = null);

/// <summary>The maintenance mode that covered the subject when the cause of a notification happened.</summary>
/// <param name="Mode">The mode; <see langword="null"/> when no maintenance covered it.</param>
public sealed record MaintenanceAtCause(Watchpoint.Maintenance.Contracts.MaintenanceNotificationMode? Mode);

/// <summary>A notification to send (spec NOT §4).</summary>
/// <param name="Kind">What it is about.</param>
/// <param name="Recipients">Who; may be empty when only subscriptions apply.</param>
/// <param name="Channels">The channels; <see langword="null"/> uses each recipient's preferred channels for the kind.</param>
/// <param name="TemplateKey">The template; <see langword="null"/> uses the default template of the kind.</param>
/// <param name="Model">The placeholder data (§6.2).</param>
/// <param name="Priority">The urgency.</param>
/// <param name="Context">What it relates to.</param>
/// <param name="Attachments">Files attached to e-mails.</param>
/// <param name="DeduplicationKey">Requests with the same key within the deduplication window are ignored.</param>
/// <param name="Id">The id of the request when its cause gives it one: a second request with it is ignored, however late.</param>
/// <param name="Maintenance">The maintenance at the time of the cause, for a message made later; <see langword="null"/> asks for the present one.</param>
public sealed record NotificationRequest(
    NotificationKind Kind,
    IReadOnlyList<RecipientRef> Recipients,
    IReadOnlyList<ChannelKind>? Channels,
    string? TemplateKey,
    JsonElement Model,
    NotificationPriority Priority,
    NotificationContext Context,
    IReadOnlyList<FileId>? Attachments = null,
    string? DeduplicationKey = null,
    Guid? Id = null,
    MaintenanceAtCause? Maintenance = null);

/// <summary>The receipt of an accepted request.</summary>
/// <param name="RequestId">The request.</param>
/// <param name="Messages">The number of messages queued.</param>
/// <param name="Duplicate">Whether the request was ignored as a duplicate.</param>
/// <param name="Suppressed">The number of messages suppressed (maintenance, quiet hours).</param>
public sealed record NotificationTicket(Guid RequestId, int Messages, bool Duplicate = false, int Suppressed = 0);
