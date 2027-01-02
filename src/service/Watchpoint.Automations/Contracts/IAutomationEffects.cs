using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Contracts;

/// <summary>An alarm a run raises (spec AUT §7.7).</summary>
/// <param name="Id">The id of the alarm, made from the step: asked for twice, it is raised once.</param>
/// <param name="Automation">The automation.</param>
/// <param name="Run">The run.</param>
/// <param name="Text">What it says; the name of the automation for one that says that it failed.</param>
/// <param name="Priority">The priority, 1 to 1000.</param>
/// <param name="Device">The device it is about; <see langword="null"/> for a system alarm.</param>
/// <param name="Identity">Who the automation acts as; <see langword="null"/>: the service says that the automation failed.</param>
/// <param name="Error">Why it failed.</param>
/// <param name="CountedIn">An alarm of the automation to count it in when that one is still open, because it raises too many (spec AUT §7.7).</param>
/// <param name="CountedInDevice">The device of that alarm.</param>
public sealed record AlarmToRaise(AlarmId Id, AutomationId Automation, AutomationRunId Run, string Text, int Priority, DeviceId? Device, UserId? Identity, string? Error = null,
    AlarmId? CountedIn = null, DeviceId? CountedInDevice = null)
{
    /// <summary>Gets the script that led to the run (spec SCR §8).</summary>
    public ScriptCause? Script { get; init; }
}

/// <summary>What a run does to an alarm.</summary>
public enum AlarmChangeKind
{
    /// <summary>Gives it another priority.</summary>
    Priority,

    /// <summary>Writes a comment.</summary>
    Comment,

    /// <summary>Closes it, acknowledging it when nobody has.</summary>
    Close,
}

/// <summary>A change of an alarm by a run.</summary>
/// <param name="Alarm">The alarm.</param>
/// <param name="Kind">The change.</param>
/// <param name="Run">The run.</param>
/// <param name="Identity">Who the automation acts as: their rights of this moment decide.</param>
/// <param name="Request">The id of the request: the same again changes nothing.</param>
/// <param name="Priority">The new priority.</param>
/// <param name="Text">The comment, or the report.</param>
public sealed record AlarmToChange(AlarmId Alarm, AlarmChangeKind Kind, AutomationRunId Run, UserId Identity, Guid Request, int? Priority = null, string? Text = null)
{
    /// <summary>Gets the script that led to the run (spec SCR §8).</summary>
    public ScriptCause? Script { get; init; }
}

/// <summary>How a message goes out.</summary>
public enum MessageChannel
{
    /// <summary>E-mail.</summary>
    Email,

    /// <summary>SMS.</summary>
    Sms,

    /// <summary>Mobile push.</summary>
    Push,
}

/// <summary>How urgent a message is.</summary>
public enum MessagePriority
{
    /// <summary>Low.</summary>
    Low,

    /// <summary>Normal.</summary>
    Normal,

    /// <summary>High.</summary>
    High,

    /// <summary>Critical: also during quiet hours.</summary>
    Critical,
}

/// <summary>Who gets a message.</summary>
/// <param name="Users">Users.</param>
/// <param name="Groups">User groups.</param>
/// <param name="Contacts">External contacts.</param>
/// <param name="Rosters">On-call rosters.</param>
public sealed record MessageRecipients(IReadOnlyList<Guid> Users, IReadOnlyList<Guid> Groups, IReadOnlyList<Guid> Contacts, IReadOnlyList<Guid> Rosters)
{
    /// <summary>Gets a value indicating whether nobody is named.</summary>
    public bool IsEmpty => Users.Count + Groups.Count + Contacts.Count + Rosters.Count == 0;
}

/// <summary>A message a run sends.</summary>
/// <param name="Id">The id of the message: a second one with it is not sent, however late.</param>
/// <param name="Run">The run.</param>
/// <param name="Identity">Who the automation acts as.</param>
/// <param name="To">Who gets it.</param>
/// <param name="Channels">How it goes out; <see langword="null"/>: as each recipient prefers.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Text">The text.</param>
/// <param name="Priority">How urgent it is.</param>
public sealed record MessageToSend(Guid Id, AutomationRunId Run, UserId Identity, MessageRecipients To, IReadOnlyList<MessageChannel>? Channels, string Subject, string Text, MessagePriority Priority);

/// <summary>A picture a run takes of a camera, as it is now.</summary>
/// <param name="Camera">The camera.</param>
/// <param name="Run">The run.</param>
/// <param name="Identity">Who the automation acts as: their rights of this moment decide.</param>
/// <param name="Alarm">The alarm it belongs to and goes with; <see langword="null"/>: it is kept as one that a person takes.</param>
public sealed record PictureToTake(DeviceId Camera, AutomationRunId Run, UserId Identity, AlarmId? Alarm);

/// <summary>A bookmark a run sets in the recording of a camera.</summary>
/// <param name="Camera">The camera.</param>
/// <param name="At">The time it marks.</param>
/// <param name="Text">What it says.</param>
/// <param name="Run">The run.</param>
/// <param name="Identity">Who the automation acts as: their rights of this moment decide.</param>
public sealed record BookmarkToSet(DeviceId Camera, DateTimeOffset At, string Text, AutomationRunId Run, UserId Identity);

/// <summary>
/// What runs do outside of the automations, commands aside; the host connects it to the alarms and the notifications. Each request has an id made from its step,
/// so that it can be asked again when the answer is lost. An error of the kind <see cref="ErrorKind.Unavailable"/> says: ask again.
/// </summary>
public interface IAutomationEffects
{
    /// <summary>Raises an alarm.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The alarm: the new one, or the open one it was counted in.</returns>
    Task<Result<AlarmId>> RaiseAsync(AlarmToRaise alarm, CancellationToken ct);

    /// <summary>Changes an alarm.</summary>
    /// <param name="change">The change.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> ChangeAsync(AlarmToChange change, CancellationToken ct);

    /// <summary>Sends a message: it is done when the message is stored to be sent.</summary>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome; <c>aut.step.nobody_notified</c> when no recipient can be reached.</returns>
    Task<Result> SendAsync(MessageToSend message, CancellationToken ct);

    /// <summary>Takes a picture of a camera and stores it. Asked again it takes another one.</summary>
    /// <param name="picture">The picture.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The file.</returns>
    Task<Result<FileId>> TakePictureAsync(PictureToTake picture, CancellationToken ct);

    /// <summary>Sets a bookmark in the recording of a camera. Asked again it sets another one.</summary>
    /// <param name="bookmark">The bookmark.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> SetBookmarkAsync(BookmarkToSet bookmark, CancellationToken ct);
}
