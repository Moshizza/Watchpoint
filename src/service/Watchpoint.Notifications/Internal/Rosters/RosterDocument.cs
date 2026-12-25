using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;

namespace Watchpoint.Notifications.Internal.Rosters;

/// <summary>The stored document of an on-call roster (CFG <c>notifications.roster</c>, spec NOT §10).</summary>
/// <param name="Name">The name.</param>
/// <param name="TimeZone">The IANA time zone of ranges and dates; <see langword="null"/> uses the site's.</param>
/// <param name="Entries">Who is on duty when.</param>
/// <param name="Fallback">Who is told when nobody on duty can be reached; never empty.</param>
internal sealed record RosterDocument(string Name, string? TimeZone, IReadOnlyList<RosterEntryDocument>? Entries, IReadOnlyList<RecipientDocument>? Fallback);

/// <summary>One line of a roster. What is given must hold together: the calendar, the ranges and the dates.</summary>
/// <param name="Order">The order of calling, lowest first. An entry with dates replaces the entries of a higher order while it is in force (a swap).</param>
/// <param name="Calendar">The SCH calendar during which the entry is on duty.</param>
/// <param name="Ranges">The weekly shifts.</param>
/// <param name="From">The first day.</param>
/// <param name="To">The last day; a night shift that begins on it goes on to its end.</param>
/// <param name="Recipients">The users and contacts, in the order of calling.</param>
internal sealed record RosterEntryDocument(int Order, string? Calendar, IReadOnlyList<RosterShift>? Ranges, DateOnly? From, DateOnly? To, IReadOnlyList<RecipientDocument>? Recipients);

/// <summary>A weekly shift. An end that is not after the start is on the next day (<c>22:00</c>–<c>06:00</c>; equal: 24 hours).</summary>
/// <param name="Days">The days on which it begins.</param>
/// <param name="Start">The start, local time.</param>
/// <param name="End">The end, local time, exclusive.</param>
internal sealed record RosterShift(IReadOnlyList<DayOfWeek>? Days, TimeOnly Start, TimeOnly End);

/// <summary>A recipient in a document: exactly one of the four, written as in the parameters of a <c>Notify</c> action (NOT §4).</summary>
internal sealed record RecipientDocument(Guid? User = null, Guid? Group = null, Guid? Contact = null, AddressDocument? Address = null)
{
    /// <summary>The recipient, or <see langword="null"/> when not exactly one is given.</summary>
    public RecipientRef? ToRef() => (User, Group, Contact, Address) switch
    {
        ({ } u, null, null, null) => new RecipientRef.User(UserId.From(u)),
        (null, { } g, null, null) => new RecipientRef.Group(UserGroupId.From(g)),
        (null, null, { } c, null) => new RecipientRef.Contact(new ContactId(c)),
        (null, null, null, { Value: not null } a) => new RecipientRef.Address(a.Channel, a.Value),
        _ => null,
    };

    /// <summary>The document of a recipient other than a roster.</summary>
    public static RecipientDocument Of(RecipientRef r) => r switch
    {
        RecipientRef.User u => new(User: u.Id.Value),
        RecipientRef.Group g => new(Group: g.Id.Value),
        RecipientRef.Contact c => new(Contact: c.Id.Value),
        RecipientRef.Address a => new(Address: new AddressDocument(a.Channel, a.Value)),
        _ => throw new ArgumentException("A roster names no roster.", nameof(r)),
    };
}

/// <summary>An ad-hoc address in a document.</summary>
internal sealed record AddressDocument(ChannelKind Channel, string Value);

/// <summary>A stored roster.</summary>
internal sealed record StoredRoster(RosterId Id, RosterDocument Document, long Version);
