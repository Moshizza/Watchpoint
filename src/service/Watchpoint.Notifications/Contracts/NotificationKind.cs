namespace Watchpoint.Notifications.Contracts;

/// <summary>What a notification is about (spec NOT §4): a lowercase dotted name; the family before the first dot selects the policies.</summary>
/// <param name="Value">The name, e.g. <c>alarm.raised</c>.</param>
public readonly record struct NotificationKind(string Value)
{
    /// <summary>An alarm was raised.</summary>
    public static NotificationKind AlarmRaised { get; } = new("alarm.raised");

    /// <summary>An alarm was escalated: a step notified its groups, or a <c>Notify</c> action ran.</summary>
    public static NotificationKind AlarmEscalated { get; } = new("alarm.escalated");

    /// <summary>An alarm was acknowledged.</summary>
    public static NotificationKind AlarmAcknowledged { get; } = new("alarm.acknowledged");

    /// <summary>The condition of an alarm is gone.</summary>
    public static NotificationKind AlarmResolved { get; } = new("alarm.resolved");

    /// <summary>An alarm was closed.</summary>
    public static NotificationKind AlarmClosed { get; } = new("alarm.closed");

    /// <summary>A reminder about an alarm still open.</summary>
    public static NotificationKind AlarmReminder { get; } = new("alarm.reminder");

    /// <summary>Many alarm messages in one (spec NOT §11). Made by the outbox, never asked for.</summary>
    public static NotificationKind AlarmSummary { get; } = new("alarm.summary");

    /// <summary>Maintenance started.</summary>
    public static NotificationKind MaintenanceStarted { get; } = new("maintenance.started");

    /// <summary>Maintenance ends soon.</summary>
    public static NotificationKind MaintenanceReminder { get; } = new("maintenance.reminder");

    /// <summary>Maintenance ended.</summary>
    public static NotificationKind MaintenanceEnded { get; } = new("maintenance.ended");

    /// <summary>A scheduled report is ready.</summary>
    public static NotificationKind ReportReady { get; } = new("report.ready");

    /// <summary>A schedule did not make its report, or not for everybody: for its owner.</summary>
    public static NotificationKind ReportFailed { get; } = new("report.failed");

    /// <summary>A schedule of reports stopped.</summary>
    public static NotificationKind ReportStopped { get; } = new("report.stopped");

    /// <summary>The portal answered a request for a licence.</summary>
    public static NotificationKind LicenceAnswered { get; } = new("licence.answered");

    /// <summary>The licence ends, or has a problem that restricts the site.</summary>
    public static NotificationKind LicenceDue { get; } = new("licence.due");

    /// <summary>The same for the people the site chose, who may have no account: names the site, the licence and the date, and has no link (spec LIC §10).</summary>
    public static NotificationKind LicenceWarning { get; } = new("licence.warning");

    /// <summary>A test of the warnings about the licence.</summary>
    public static NotificationKind LicenceTest { get; } = new("licence.test");

    /// <summary>A scheduled publish of the configuration did not take place: for who scheduled it.</summary>
    public static NotificationKind PublishFailed { get; } = new("config.publish_failed");

    /// <summary>A system event (health, quota, modem…).</summary>
    public static NotificationKind SystemEvent { get; } = new("system.event");

    /// <summary>A message of an automation.</summary>
    public static NotificationKind Custom { get; } = new("custom");

    /// <summary>A message of a script (spec SCR §7).</summary>
    public static NotificationKind ScriptMessage { get; } = new("script.message");

    /// <summary>A verification code for a user's own e-mail address or phone.</summary>
    public static NotificationKind ContactVerification { get; } = new("contact.verification");

    /// <summary>Gets every built-in kind (default templates exist for each).</summary>
    public static IReadOnlyList<NotificationKind> All { get; } =
    [
        AlarmRaised, AlarmEscalated, AlarmAcknowledged, AlarmResolved, AlarmClosed, AlarmReminder, AlarmSummary, MaintenanceStarted, MaintenanceReminder, MaintenanceEnded, ReportReady, ReportFailed, ReportStopped,
        LicenceAnswered, LicenceDue, LicenceWarning, LicenceTest, PublishFailed, SystemEvent, Custom, ScriptMessage, ContactVerification,
    ];

    /// <summary>Gets a value indicating whether the kind is about an alarm (visibility check and alarm timeline apply).</summary>
    public bool IsAlarm => Value?.StartsWith("alarm.", StringComparison.Ordinal) == true;

    /// <summary>Gets a value indicating whether it is about the licence.</summary>
    public bool IsLicence => Value?.StartsWith("licence.", StringComparison.Ordinal) == true;

    /// <summary>Gets a value indicating whether it gives way: it goes after every other message of its channel, and takes a small part of the quota, however urgent it is said to be (spec NOT §7, §11).</summary>
    public bool GivesWay => IsLicence || this == ScriptMessage;

    /// <summary>Gets a value indicating whether it is for people who may have no account: no link into the product, nothing else about the site.</summary>
    public bool ForOutsiders => this == LicenceWarning || this == LicenceTest;

    /// <summary>Gets a value indicating whether maintenance suppression lets the kind through (<c>maintenance.*</c>, <c>system.*</c>, <c>licence.*</c>, verification codes).</summary>
    public bool PassesMaintenance => Value is not null && (Value.StartsWith("maintenance.", StringComparison.Ordinal) || Value.StartsWith("system.", StringComparison.Ordinal)
        || IsLicence
        || Value == "contact.verification");

    /// <summary>Gets a value indicating whether it is for its recipients alone, so that subscriptions do not apply (<c>report.*</c>, <c>licence.*</c>, <c>config.*</c>, messages of scripts, verification codes).</summary>
    public bool RecipientsOnly => Value is not null && (Value.StartsWith("report.", StringComparison.Ordinal) || Value.StartsWith("config.", StringComparison.Ordinal) || GivesWay || Value == "contact.verification");

    /// <summary>Gets a value indicating whether quiet hours delay rather than drop it by default (<c>report.*</c>, <c>licence.*</c>, <c>config.*</c>).</summary>
    public bool DelayedByDefault => Value is not null && (Value.StartsWith("report.", StringComparison.Ordinal) || Value.StartsWith("config.", StringComparison.Ordinal) || IsLicence);

    /// <summary>Gets a value indicating whether the name is well-formed (lowercase letters, digits and dots, 1–64 characters).</summary>
    public bool IsValid => !string.IsNullOrEmpty(Value) && Value.Length <= 64 && Value.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_')
        && Value[0] is >= 'a' and <= 'z' && !Value.EndsWith('.');

    /// <inheritdoc />
    public override string ToString() => Value ?? string.Empty;
}
