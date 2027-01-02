namespace Watchpoint.Notifications.Contracts;

/// <summary>What another module shows of its own recipients: who they are, whether a message would reach them, and what became of it (spec NOT §5.1).</summary>
public interface INotificationReach
{
    /// <summary>Opens groups and says of each person over which channels they can be reached now.</summary>
    /// <param name="recipients">Users, groups and contacts.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The persons, each once, and the recipients that stand for nobody.</returns>
    Task<IReadOnlyList<ReachablePerson>> PeopleAsync(IReadOnlyList<RecipientRef> recipients, CancellationToken ct);

    /// <summary>The names of recipients.</summary>
    /// <param name="recipients">Users, groups and contacts.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A name for each, in their order; empty when it is not known.</returns>
    Task<IReadOnlyList<string>> NamesAsync(IReadOnlyList<RecipientRef> recipients, CancellationToken ct);

    /// <summary>Who is meant by an id or a name: the sign-in name of a user, the name of a group in its default language, that of a contact or a roster.</summary>
    /// <param name="type">What it is.</param>
    /// <param name="idOrName">The id or the name, exactly.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>All that fit: none when there is none, more than one when a name was given twice.</returns>
    Task<IReadOnlyList<RecipientRef>> FindAsync(RecipientType type, string idOrName, CancellationToken ct);

    /// <summary>The channels the site has set up and switched on: one that sends e-mail, one that sends SMS, and every webhook endpoint.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The channels; a webhook endpoint by its instance id.</returns>
    Task<IReadOnlyList<ReadyChannel>> ChannelsAsync(CancellationToken ct);

    /// <summary>What became of the messages of some requests.</summary>
    /// <param name="requests">The ids of the requests.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Their messages.</returns>
    Task<IReadOnlyList<NotificationMessageDto>> MessagesAsync(IReadOnlyCollection<Guid> requests, CancellationToken ct);
}

/// <summary>What can be found by its name.</summary>
public enum RecipientType
{
    /// <summary>A user.</summary>
    User,

    /// <summary>A user group.</summary>
    Group,

    /// <summary>An external contact.</summary>
    Contact,

    /// <summary>An on-call roster.</summary>
    Roster,
}

/// <summary>A person behind a recipient.</summary>
/// <param name="Recipient">The user or contact; the group as it was given when nobody is in it.</param>
/// <param name="Name">The name; empty when it is not known.</param>
/// <param name="Problem">Why nothing is sent to them: <c>unknown</c>, <c>disabled</c>, <c>empty</c> (a group); <see langword="null"/> when nothing is in the way.</param>
/// <param name="Email">Whether there is an e-mail address that may be used.</param>
/// <param name="Sms">Whether there is a phone number that may be used.</param>
public sealed record ReachablePerson(RecipientRef Recipient, string Name, string? Problem, AddressState Email, AddressState Sms);

/// <summary>Whether a person has an address on a channel.</summary>
public enum AddressState
{
    /// <summary>None.</summary>
    Missing,

    /// <summary>A user has not verified it: it is not used.</summary>
    NotVerified,

    /// <summary>It can be used.</summary>
    Usable,
}

/// <summary>A channel that can send.</summary>
/// <param name="Kind">The kind.</param>
/// <param name="Instance">The instance id.</param>
/// <param name="LicenceRoom">Whether its quotas are large enough that a message that gives way, such as one about the licence, can go out at all (spec NOT §11).</param>
public sealed record ReadyChannel(ChannelKind Kind, string Instance, bool LicenceRoom = true);

/// <summary>Says whether the reason of a warning still holds (wired by the host); asked before one is sent that waited (spec NOT §7).</summary>
public interface INotificationStillDue
{
    /// <summary>Whether the reason of a request still holds.</summary>
    /// <param name="request">The id of the request.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="true"/> also when it is not known.</returns>
    ValueTask<bool> IsAsync(Guid request, CancellationToken ct);
}
