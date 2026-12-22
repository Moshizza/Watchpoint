namespace Watchpoint.Notifications.Contracts.Contacts;

/// <summary>A person outside the users who receives notifications (spec NOT §5); personal data subject to privacy erasure.</summary>
/// <param name="Id">The contact.</param>
/// <param name="Name">The name.</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="Phone">The phone (E.164).</param>
/// <param name="Language">The language.</param>
/// <param name="TimeZone">The IANA time zone; <see langword="null"/> uses the site's.</param>
/// <param name="PreferredChannels">The channels used when a request names none.</param>
/// <param name="Notes">Notes.</param>
/// <param name="Version">The version.</param>
public sealed record ExternalContact(ContactId Id, string Name, string? Email, string? Phone, string Language, string? TimeZone,
    IReadOnlyList<ChannelKind> PreferredChannels, string? Notes, long Version);
