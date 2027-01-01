namespace Watchpoint.Licensing.Contracts;

/// <summary>How the warnings about the licence reach the people the site chose (spec LIC §10); the host connects it to the notifications, which have the addresses and the channels.</summary>
public interface ILicenceWarningPort
{
    /// <summary>Opens groups and says over which channels each person can be reached now.</summary>
    /// <param name="recipients">Who was chosen.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The persons, each once, and the recipients that stand for nobody.</returns>
    Task<IReadOnlyList<WarnedPerson>> PeopleAsync(IReadOnlyList<WarningRecipient> recipients, CancellationToken ct);

    /// <summary>The names of who was chosen.</summary>
    /// <param name="recipients">Who was chosen.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A name for each, in their order; empty when it is not known.</returns>
    Task<IReadOnlyList<string>> NamesAsync(IReadOnlyList<WarningRecipient> recipients, CancellationToken ct);

    /// <summary>The channels that the site has set up and switched on.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The channels.</returns>
    Task<IReadOnlyList<WarningChannel>> ChannelsAsync(CancellationToken ct);

    /// <summary>Hands over a warning; one with a known id is not sent again, whichever node asks.</summary>
    /// <param name="warning">The warning.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that fails when it was not taken.</returns>
    Task SendAsync(LicenceWarning warning, CancellationToken ct);

    /// <summary>What became of messages.</summary>
    /// <param name="requests">The ids of warnings or notices.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The messages that were made of them.</returns>
    Task<IReadOnlyList<WarningOutcome>> OutcomesAsync(IReadOnlyCollection<Guid> requests, CancellationToken ct);
}

/// <summary>Says whether the reason of a warning still holds.</summary>
public interface ILicenceWarningsDue
{
    /// <summary>Whether what a warning announced is still true; <see langword="true"/> when it is not known.</summary>
    /// <param name="request">The id of the warning.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it is worth sending.</returns>
    ValueTask<bool> IsStillDueAsync(Guid request, CancellationToken ct);
}

/// <summary>What a <see cref="WarningRecipient"/> is.</summary>
public enum WarningRecipientKind
{
    /// <summary>A user.</summary>
    User,

    /// <summary>The members of a user group.</summary>
    Group,

    /// <summary>An external contact, who needs no account.</summary>
    Contact,
}

/// <summary>Somebody who was chosen for the warnings.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Id">Its id.</param>
public sealed record WarningRecipient(WarningRecipientKind Kind, Guid Id);

/// <summary>The channel of a warning.</summary>
public enum WarningChannelKind
{
    /// <summary>E-mail.</summary>
    Email,

    /// <summary>SMS.</summary>
    Sms,

    /// <summary>A webhook endpoint, which is a recipient of its own.</summary>
    Webhook,
}

/// <summary>A channel that can send.</summary>
/// <param name="Kind">The kind.</param>
/// <param name="Instance">Its name in the notifications.</param>
/// <param name="Room">Whether its sending quotas let a message about the licence through at all.</param>
public sealed record WarningChannel(WarningChannelKind Kind, string Instance, bool Room = true);

/// <summary>Whether a person has an address that may be used.</summary>
public enum WarningAddress
{
    /// <summary>None.</summary>
    Missing,

    /// <summary>A user has not verified it.</summary>
    NotVerified,

    /// <summary>It can be used.</summary>
    Usable,
}

/// <summary>A person behind a <see cref="WarningRecipient"/>.</summary>
/// <param name="Recipient">The user or contact; the group when nobody is in it.</param>
/// <param name="Name">The name; empty when it is not known.</param>
/// <param name="Problem">Why nothing is sent to them: <c>unknown</c>, <c>disabled</c>, <c>empty</c>; <see langword="null"/> when nothing is in the way.</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="Sms">The phone number.</param>
public sealed record WarnedPerson(WarningRecipient Recipient, string Name, string? Problem, WarningAddress Email, WarningAddress Sms);

/// <summary>One warning for one person, or one webhook endpoint, over one channel.</summary>
/// <param name="Id">The same on every node and after a restart.</param>
/// <param name="To">The person; <see langword="null"/> for a webhook endpoint.</param>
/// <param name="Channel">The channel.</param>
/// <param name="Webhook">The webhook endpoint.</param>
/// <param name="Kind">What it says; <see langword="null"/> for a test.</param>
/// <param name="Problem">The problem.</param>
/// <param name="Until">The date it is about.</param>
/// <param name="LicenceId">The licence; <see langword="null"/> when there is none.</param>
public sealed record LicenceWarning(Guid Id, WarningRecipient? To, WarningChannelKind Channel, string? Webhook, LicenceNoticeKind? Kind, LicenceIssueKind? Problem = null,
    DateTimeOffset? Until = null, string? LicenceId = null);

/// <summary>Where a warning is.</summary>
public enum WarningStatus
{
    /// <summary>It waits for its turn, for room in the quota, for the end of quiet hours, or to be tried again.</summary>
    Waiting,

    /// <summary>It was handed over to the mail server, the SMS provider or the endpoint.</summary>
    Sent,

    /// <summary>It failed and is not tried again.</summary>
    Failed,

    /// <summary>It was not sent, because its reason was gone or because of quiet hours.</summary>
    NotSent,
}

/// <summary>What became of a message.</summary>
/// <param name="Request">The warning or notice.</param>
/// <param name="Person">The user or contact; <see langword="null"/> for a webhook endpoint.</param>
/// <param name="Channel">The channel.</param>
/// <param name="Address">The webhook endpoint; <see langword="null"/> for a person.</param>
/// <param name="Status">Where it is.</param>
/// <param name="At">Since when.</param>
/// <param name="NextAttemptAt">When it is tried next, while it waits.</param>
/// <param name="Error">Why it waits or failed: a code, or the words of the mail server.</param>
public sealed record WarningOutcome(Guid Request, Guid? Person, WarningChannelKind Channel, string? Address, WarningStatus Status, DateTimeOffset At, DateTimeOffset? NextAttemptAt, string? Error);
