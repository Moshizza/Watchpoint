using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Rosters;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>A recipient after expansion: one person or address, with what rendering and routing need.</summary>
/// <param name="Key">The identity used to merge duplicates (<c>user:…</c>, <c>contact:…</c>, <c>email:…</c>).</param>
/// <param name="Kind"><c>user</c>, <c>contact</c> or <c>address</c>.</param>
/// <param name="Id">The user or contact id.</param>
/// <param name="Label">The display name (or the address).</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="EmailVerified">Whether the e-mail address may be used (verified for users; always for contacts and ad-hoc addresses).</param>
/// <param name="Phone">The phone.</param>
/// <param name="PhoneVerified">Whether the phone may be used.</param>
/// <param name="Webhook">The webhook endpoint instance (ad-hoc webhook recipients).</param>
/// <param name="Culture">The culture.</param>
/// <param name="TimeZone">The IANA time zone.</param>
/// <param name="Channels">The channels when the request names none: subscription channels, else preferred channels for the kind.</param>
/// <param name="QuietCalendar">The quiet-hours calendar.</param>
/// <param name="DeliverLater">Delay rather than drop during quiet hours.</param>
internal sealed record ResolvedRecipient(
    string Key,
    string Kind,
    Guid? Id,
    string Label,
    string? Email,
    bool EmailVerified,
    string? Phone,
    bool PhoneVerified,
    string? Webhook,
    string Culture,
    string TimeZone,
    IReadOnlyList<ChannelKind> Channels,
    string? QuietCalendar,
    bool? DeliverLater)
{
    public UserId? User => Kind == "user" && Id is { } id ? UserId.From(id) : null;

    /// <summary>The address on a channel, when one may be used.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="allowUnverified">Whether unverified addresses may be used (verification messages).</param>
    /// <returns>The address, or <see langword="null"/>.</returns>
    public string? AddressFor(ChannelKind channel, bool allowUnverified = false) => channel switch
    {
        ChannelKind.Email when Email is { Length: > 0 } && (EmailVerified || allowUnverified) => Email,
        ChannelKind.Sms when Phone is { Length: > 0 } && (PhoneVerified || allowUnverified) => Phone,
        ChannelKind.Webhook => Webhook,
        ChannelKind.Push when User is { } u => u.Value.ToString(),
        _ => null,
    };
}

/// <summary>
/// Expands the recipients of a request (spec NOT §4 step 3): groups to members, rosters to the entries on duty, users only when enabled persons
/// (template, script and expired users never receive notifications), contacts from the configuration, ad-hoc addresses as given. Duplicates
/// merge (first occurrence wins).
/// </summary>
internal sealed class RecipientResolver(IUserDirectory users, IUserGroupService? groups, IOnCallResolver? rosters, Func<string> siteTimeZone)
{
    /// <summary>Creates the resolver with a fixed site time zone (tests).</summary>
    public RecipientResolver(IUserDirectory users, IUserGroupService? groups, IOnCallResolver? rosters, string siteTimeZone)
        : this(users, groups, rosters, () => siteTimeZone)
    {
    }

    public IReadOnlyList<ResolvedRecipient> Resolve(IEnumerable<RecipientRef> refs, NotificationKind kind, Snapshot config, IReadOnlySet<(Guid User, ChannelKind Channel, string Address)> verified,
        DateTimeOffset now, Action<string, string>? skipped = null)
    {
        ArgumentNullException.ThrowIfNull(refs);
        ArgumentNullException.ThrowIfNull(config);
        var result = new Dictionary<string, ResolvedRecipient>(StringComparer.Ordinal);
        foreach (var r in refs)
        {
            Expand(r, kind, config, verified, now, result, skipped, depth: 0);
        }

        return [.. result.Values];
    }

    /// <summary>The users the references reach (directly, through groups and rosters), for the verified-address lookup.</summary>
    public IReadOnlyCollection<Guid> Users(IEnumerable<RecipientRef> refs, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(refs);
        var users = new HashSet<Guid>();
        void Walk(RecipientRef r, int depth)
        {
            switch (r)
            {
                case RecipientRef.User u:
                    users.Add(u.Id.Value);
                    break;
                case RecipientRef.Group g when groups?.Get(g.Id).TryGetValue(out var group, out _) == true:
                    users.UnionWith(group.Members.Select(m => m.Value));
                    break;
                case RecipientRef.Roster roster when depth < 3:
                    foreach (var entry in rosters?.OnDuty(roster.Id, now) ?? [])
                    {
                        Walk(entry, depth + 1);
                    }

                    break;
            }
        }

        foreach (var r in refs)
        {
            Walk(r, 0);
        }

        return users;
    }

    /// <summary>A user as a recipient, or <see langword="null"/> when the user may not receive notifications.</summary>
    public ResolvedRecipient? ForUser(UserId id, NotificationKind kind, Snapshot config, IReadOnlySet<(Guid User, ChannelKind Channel, string Address)> verified,
        DateTimeOffset now, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(config);
        reason = null;
        if (!users.Get(id).TryGetValue(out var user, out _))
        {
            reason = "unknown";
            return null;
        }

        if (!user.Enabled || user.Kind is UserKind.Template or UserKind.Script || (user.ValidUntil is { } until && until <= now) || (user.ValidFrom is { } from && from > now))
        {
            reason = user.Kind == UserKind.Template ? "template" : "disabled";
            return null;
        }

        var settings = config.SettingsOf(id);
        var email = user.Email;
        var phone = user.Phone;
        return new ResolvedRecipient("user:" + id.Value, "user", id.Value, user.DisplayName, email,
            email is not null && verified.Contains((id.Value, ChannelKind.Email, email)), phone,
            phone is not null && verified.Contains((id.Value, ChannelKind.Sms, phone)), null,
            user.Language, user.TimeZone ?? siteTimeZone(), settings.ChannelsFor(kind), settings.QuietCalendar, settings.DeliverLater);
    }

    private void Expand(RecipientRef r, NotificationKind kind, Snapshot config, IReadOnlySet<(Guid, ChannelKind, string)> verified, DateTimeOffset now,
        Dictionary<string, ResolvedRecipient> into, Action<string, string>? skipped, int depth)
    {
        switch (r)
        {
            case RecipientRef.User u:
                if (ForUser(u.Id, kind, config, verified, now, out var reason) is { } user)
                {
                    into.TryAdd(user.Key, user);
                }
                else
                {
                    skipped?.Invoke("user:" + u.Id.Value, reason!);
                }

                break;
            case RecipientRef.Group g:
                if (groups?.Get(g.Id).TryGetValue(out var group, out _) == true)
                {
                    foreach (var member in group.Members)
                    {
                        Expand(new RecipientRef.User(member), kind, config, verified, now, into, skipped, depth);
                    }
                }
                else
                {
                    skipped?.Invoke("group:" + g.Id.Value, "unknown");
                }

                break;
            case RecipientRef.Contact c:
                if (config.Contacts.TryGetValue(c.Id, out var contact))
                {
                    into.TryAdd("contact:" + c.Id.Value, new ResolvedRecipient("contact:" + c.Id.Value, "contact", c.Id.Value, contact.Name, contact.Email, true,
                        contact.Phone, true, null, contact.Language, contact.TimeZone ?? siteTimeZone(), contact.PreferredChannels, null, null));
                }
                else
                {
                    skipped?.Invoke("contact:" + c.Id.Value, "unknown");
                }

                break;
            case RecipientRef.Roster roster when depth < 3:
                foreach (var entry in rosters?.OnDuty(roster.Id, now) ?? [])
                {
                    Expand(entry, kind, config, verified, now, into, skipped, depth + 1);
                }

                break;
            case RecipientRef.Address a:
                var key = a.Channel.ToString().ToLowerInvariant() + ":" + a.Value;
                into.TryAdd(key, new ResolvedRecipient(key, "address", null, a.Value,
                    a.Channel == ChannelKind.Email ? a.Value : null, true, a.Channel == ChannelKind.Sms ? a.Value : null, true,
                    a.Channel == ChannelKind.Webhook ? a.Value : null, "en", siteTimeZone(), [a.Channel], null, null));
                break;
        }
    }
}
