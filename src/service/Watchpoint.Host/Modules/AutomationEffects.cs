using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>What automations do outside, commands aside (spec AUT §7.7): alarms through ALM, messages through NOT.</summary>
/// <param name="raising">Raises alarms.</param>
/// <param name="alarms">Changes alarms.</param>
/// <param name="notifications">Sends messages.</param>
internal sealed class AutomationEffects(IAutomationAlarms raising, IAlarmService alarms, INotificationService notifications) : IAutomationEffects
{
    public Task<Result<AlarmId>> RaiseAsync(AlarmToRaise alarm, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        return raising.RaiseAsync(new AutomationAlarm(alarm.Id, alarm.Automation, alarm.Run, alarm.Text, alarm.Priority, alarm.Device, alarm.Identity, alarm.Error,
            alarm.CountedIn, alarm.CountedInDevice), ct);
    }

    public Task<Result> ChangeAsync(AlarmToChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        // Without a session: the rights of the identity decide, as for commands (ALM §7.3).
        var actor = new AlarmActor(change.Identity, null, ClientKind.Api) { Request = change.Request, Run = change.Run };
        return change.Kind switch
        {
            AlarmChangeKind.Priority => alarms.SetPriorityAsync(change.Alarm, actor, change.Priority!.Value, ct),
            AlarmChangeKind.Comment => alarms.CommentAsync(change.Alarm, actor, change.Text!, null, ct),
            AlarmChangeKind.Close => alarms.FinishAsync(change.Alarm, actor, change.Text, ct),
            _ => throw new InvalidOperationException($"Unknown change {change.Kind}."),
        };
    }

    public async Task<Result> SendAsync(MessageToSend message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var request = new NotificationRequest(
            NotificationKind.Custom,
            [
                .. message.To.Users.Select(u => new RecipientRef.User(UserId.From(u))), .. message.To.Groups.Select(g => new RecipientRef.Group(UserGroupId.From(g))),
                .. message.To.Contacts.Select(c => new RecipientRef.Contact(new ContactId(c))), .. message.To.Rosters.Select(r => new RecipientRef.Roster(new RosterId(r))),
            ],
            message.Channels?.Select(c => Enum.Parse<ChannelKind>(c.ToString())).ToList(),
            null,
            JsonSerializer.SerializeToElement(new { message = new { subject = message.Subject, text = message.Text } }),
            Enum.Parse<NotificationPriority>(message.Priority.ToString()),
            new NotificationContext(message.Run.Value, new NotificationIssuer("Automations", message.Identity)),
            Id: message.Id);
        if (!(await notifications.SendAsync(request, ct).ConfigureAwait(false)).TryGetValue(out var ticket, out var error))
        {
            return Result.Failure(error);
        }

        // Held back by quiet hours or maintenance is not the same as nobody.
        return ticket.Duplicate || ticket.Messages + ticket.Suppressed > 0 ? Result.Success() : Result.Failure(Error.Create(ErrorKind.Unprocessable, AutomationErrors.StepNobodyNotified));
    }
}
