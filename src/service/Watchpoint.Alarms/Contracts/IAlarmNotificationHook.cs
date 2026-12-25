using System.Text.Json;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Contracts;

/// <summary>A notification ALM asks for: an escalation step (ALM §11) or a <c>Notify</c> action (ALM §14), as the record of the transition says it.</summary>
/// <param name="Id">The notification: the same whenever the record is read again, so that it is sent once.</param>
/// <param name="Alarm">The alarm after the transition.</param>
/// <param name="Reason">Why: <c>escalated</c> or <c>action</c>.</param>
/// <param name="UserGroups">The user groups to notify.</param>
/// <param name="On">The transition.</param>
/// <param name="At">When the alarm changed.</param>
public sealed record AlarmNotification(Guid Id, Alarm Alarm, string Reason, IReadOnlyList<UserGroupId> UserGroups, AlarmActionOn On, DateTimeOffset At)
{
    /// <summary>Gets the action parameters (channels, recipients, template), for <c>action</c>.</summary>
    public JsonElement? Parameters { get; init; }

    /// <summary>Gets what <see cref="IAlarmNotificationHook.PolicyNow"/> said when the alarm changed.</summary>
    public string? Policy { get; init; }

    /// <summary>Gets a value indicating whether it comes long after the alarm changed: the message says since when.</summary>
    public bool Late { get; init; }
}

/// <summary>Why a notification is not sent at all.</summary>
public enum AlarmNotificationSkip
{
    /// <summary>It is late, and the alarm is closed meanwhile.</summary>
    Outdated,

    /// <summary>It cannot be made into a message, however often it is tried: somebody must know that nobody was reached.</summary>
    Impossible,
}

/// <summary>This notification cannot be stored although the store works: another try helps only if the reason goes away.</summary>
public sealed class AlarmNotificationRefusedException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="AlarmNotificationRefusedException"/> class.</summary>
    public AlarmNotificationRefusedException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AlarmNotificationRefusedException"/> class.</summary>
    /// <param name="message">What is wrong.</param>
    public AlarmNotificationRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AlarmNotificationRefusedException"/> class.</summary>
    /// <param name="message">What is wrong.</param>
    /// <param name="innerException">The cause.</param>
    public AlarmNotificationRefusedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The notification hook (spec ALM §11, §14): NOT implements it; without NOT the default implementation logs.</summary>
public interface IAlarmNotificationHook
{
    /// <summary>
    /// What the site has decided about notifications of a device at this moment (a maintenance mode). It is written into the record of the
    /// transition, because the message may be made much later. Called on the alarm's partition: from memory, and never throws.
    /// </summary>
    /// <param name="device">The source of the alarm.</param>
    /// <returns>The policy, or <see langword="null"/> for none.</returns>
    string? PolicyNow(DeviceId? device);

    /// <summary>Stores the messages of a notification for delivery, once per <see cref="AlarmNotification.Id"/>. They are kept when it returns.</summary>
    /// <param name="notification">The notification.</param>
    /// <param name="ct">Cancels.</param>
    /// <returns><see langword="false"/> when the notification was known already.</returns>
    /// <exception cref="AlarmNotificationRefusedException">Only this notification fails. Any other exception: nothing can be stored now, try again.</exception>
    Task<bool> NotifyAsync(AlarmNotification notification, CancellationToken ct);

    /// <summary>Remembers that a notification is not sent.</summary>
    /// <param name="notification">The notification.</param>
    /// <param name="why">Why.</param>
    /// <param name="ct">Cancels.</param>
    /// <returns><see langword="false"/> when the notification was known already.</returns>
    /// <exception cref="AlarmNotificationRefusedException">Only this one cannot be remembered. Any other exception: nothing can be stored now, try again.</exception>
    Task<bool> SkipAsync(AlarmNotification notification, AlarmNotificationSkip why, CancellationToken ct);
}

/// <summary>How far the notifications of alarms are behind (spec HLT §5).</summary>
public interface IAlarmNotifierStatus
{
    /// <summary>Gets how old the oldest alarm record is whose notifications are not stored yet; <see langword="null"/> on a node that does not do this work.</summary>
    TimeSpan? Behind { get; }
}
