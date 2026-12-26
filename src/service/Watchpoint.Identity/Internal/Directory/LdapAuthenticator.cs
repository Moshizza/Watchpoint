using Microsoft.Extensions.Logging;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Providers;

namespace Watchpoint.Identity.Internal.Directory;

/// <summary>Outcome of a directory authentication.</summary>
internal enum DirectoryOutcomeKind
{
    /// <summary>User found and password accepted.</summary>
    Authenticated,

    /// <summary>No entry for the login (the next provider may know it).</summary>
    NotFound,

    /// <summary>Wrong password, or the login matches several entries.</summary>
    InvalidCredentials,

    /// <summary>No server could be used (transport, TLS, service account refused).</summary>
    Unavailable,
}

/// <summary>Result of <see cref="LdapAuthenticator.AuthenticateAsync"/>.</summary>
internal sealed record DirectoryOutcome(DirectoryOutcomeKind Kind, ExternalAccount? Account = null)
{
    public static readonly DirectoryOutcome NotFound = new(DirectoryOutcomeKind.NotFound);
    public static readonly DirectoryOutcome InvalidCredentials = new(DirectoryOutcomeKind.InvalidCredentials);
    public static readonly DirectoryOutcome Unavailable = new(DirectoryOutcomeKind.Unavailable);
}

/// <summary>
/// Directory sign-in (spec IDN §8): bind with the service account, search the user (login escaped per RFC 4515), read
/// the attributes and groups, then bind as the user's DN with the password (never stored). Servers are tried in order;
/// only a transport failure moves to the next server, so a wrong password is never tried twice.
/// </summary>
internal sealed class LdapAuthenticator
{
    internal const string NestedMembershipRule = "1.2.840.113556.1.4.1941";
    internal const int MaxGroups = 1000;

    private readonly ILdapConnector _connector;
    private readonly IdentityProviderStore _store;
    private readonly ILogger? _logger;

    public LdapAuthenticator(ILdapConnector connector, IdentityProviderStore store, ILogger<LdapAuthenticator>? logger = null)
    {
        _connector = connector ?? throw new ArgumentNullException(nameof(connector));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger;
    }

    /// <summary>Builds the user filter for a login.</summary>
    internal static string UserFilter(LdapProviderSettings settings, string login) =>
        settings.UserFilter.Replace("{login}", LdapEscaping.EscapeFilterValue(login), StringComparison.Ordinal);

    /// <summary>Builds the group search filter for a user DN, or null for <see cref="LdapGroupMembership.MemberOf"/>.</summary>
    internal static string? GroupFilter(LdapProviderSettings settings, string userDn) => settings.GroupMembership switch
    {
        LdapGroupMembership.NestedMemberOf => $"(member:{NestedMembershipRule}:={LdapEscaping.EscapeFilterValue(userDn)})",
        LdapGroupMembership.GroupSearch => settings.GroupFilter!.Replace("{dn}", LdapEscaping.EscapeFilterValue(userDn), StringComparison.Ordinal),
        _ => null,
    };

    public async Task<DirectoryOutcome> AuthenticateAsync(IdentityProvider provider, string login, string password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var settings = provider.Ldap ?? throw new ArgumentException("Not an LDAP provider.", nameof(provider));

        // An empty password is an unauthenticated bind, which most servers accept (RFC 4513 §5.1.2): never send it.
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(login))
        {
            return DirectoryOutcome.InvalidCredentials;
        }

        // Insecure transport is refused unless the provider explicitly allows it (also checked when saving).
        if (settings.Tls == LdapTlsMode.None && !settings.AllowInsecure)
        {
            return DirectoryOutcome.Unavailable;
        }

        foreach (var server in settings.Servers)
        {
            if (!Uri.TryCreate(server, UriKind.Absolute, out var uri))
            {
                continue;
            }

            try
            {
                return await AuthenticateOnAsync(provider, settings, uri, login.Trim(), password, ct).ConfigureAwait(false);
            }
            catch (LdapTransportException ex)
            {
                if (_logger is not null)
                {
                    IdentityLog.DirectoryServerFailed(_logger, uri.GetLeftPart(UriPartial.Authority), provider.Id, ex.Message);
                }
            }
        }

        return DirectoryOutcome.Unavailable;
    }

    private async Task<DirectoryOutcome> AuthenticateOnAsync(IdentityProvider provider, LdapProviderSettings settings, Uri server, string login, string password, CancellationToken ct)
    {
        var connection = await _connector.ConnectAsync(server, settings, ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var serviceBind = await _store.UseSecretAsync(provider, "ldap-bind", secret => connection.BindAsync(settings.BindDn, secret, ct), ct).ConfigureAwait(false);
            if (!serviceBind.TryGetValue(out var bindTask, out _))
            {
                return DirectoryOutcome.Unavailable;
            }

            var bindCode = await bindTask.ConfigureAwait(false);
            if (bindCode != LdapResultCodes.Success)
            {
                Refused(provider, "service account bind", bindCode);
                return DirectoryOutcome.Unavailable;
            }

            var attributes = settings.EffectiveAttributes;
            var search = await connection.SearchAsync(settings.UserSearchBase, LdapScope.Subtree, UserFilter(settings, login), Wanted(settings), 2, ct).ConfigureAwait(false);
            if (search.ResultCode is not (LdapResultCodes.Success or LdapResultCodes.SizeLimitExceeded))
            {
                Refused(provider, "user search", search.ResultCode);
                return search.ResultCode == LdapResultCodes.NoSuchObject ? DirectoryOutcome.NotFound : DirectoryOutcome.Unavailable;
            }

            if (search.Entries.Count == 0)
            {
                return DirectoryOutcome.NotFound;
            }

            if (search.Entries.Count > 1)
            {
                // Ambiguous login: refuse rather than pick one.
                return DirectoryOutcome.InvalidCredentials;
            }

            var entry = search.Entries[0];
            var (groupCode, groups, complete) = await GroupsAsync(connection, settings, entry, ct).ConfigureAwait(false);
            if (groupCode is not (LdapResultCodes.Success or LdapResultCodes.SizeLimitExceeded))
            {
                // Not the same as "in no group": the rights of the mappings would go.
                Refused(provider, "group search", groupCode);
                return DirectoryOutcome.Unavailable;
            }

            // The password check: bind as the user (the service account's rights are dropped with it).
            var userBind = await connection.BindAsync(entry.Dn, password, ct).ConfigureAwait(false);
            if (userBind != LdapResultCodes.Success)
            {
                return DirectoryOutcome.InvalidCredentials;
            }

            return new DirectoryOutcome(DirectoryOutcomeKind.Authenticated, new ExternalAccount(
                ExternalId(entry, attributes),
                login,
                entry.First(attributes.DisplayName),
                entry.First(attributes.Email),
                entry.First(attributes.Phone),
                entry.First(attributes.Language),
                groups,
                complete));
        }
    }

    /// <summary>The attributes a sign-in reads of a user.</summary>
    internal static List<string> Wanted(LdapProviderSettings settings)
    {
        var attributes = settings.EffectiveAttributes;
        var wanted = new List<string> { attributes.DisplayName, attributes.Email, attributes.Phone, attributes.Language };
        if (attributes.UniqueId is not null)
        {
            wanted.Add(attributes.UniqueId);
        }

        if (settings.GroupMembership == LdapGroupMembership.MemberOf)
        {
            wanted.Add("memberOf");
        }

        return wanted;
    }

    /// <summary>The DNs of the groups of a user, the result code of the search for them, and whether these are all the groups.</summary>
    internal static async Task<(int Code, IReadOnlyList<string> Groups, bool Complete)> GroupsAsync(ILdapConnection connection, LdapProviderSettings settings, LdapEntry user, CancellationToken ct)
    {
        if (GroupFilter(settings, user.Dn) is not { } filter)
        {
            // Active Directory gives a long attribute in parts, "memberOf;range=0-1499", and "memberOf" itself empty.
            var part = user.Attributes.Keys.FirstOrDefault(name => name.StartsWith("memberOf;range=", StringComparison.OrdinalIgnoreCase));
            return part is null
                ? (LdapResultCodes.Success, user.Strings("memberOf"), true)
                : (LdapResultCodes.Success, user.Strings(part), part.EndsWith('*'));
        }

        var search = await connection.SearchAsync(settings.GroupSearchBase!, LdapScope.Subtree, filter, ["1.1"], MaxGroups, ct).ConfigureAwait(false);
        return (search.ResultCode, [.. search.Entries.Select(e => e.Dn)], search.ResultCode == LdapResultCodes.Success);
    }

    // objectGUID is 16 raw bytes; entryUUID is text; without either the DN is the id.
    internal static string ExternalId(LdapEntry entry, LdapAttributeMap attributes)
    {
        if (attributes.UniqueId is { } attribute && entry.Attributes.TryGetValue(attribute, out var values) && values.Count > 0)
        {
            var raw = values[0];
            if (raw.Length == 16 && attribute.Equals("objectGUID", StringComparison.OrdinalIgnoreCase))
            {
                return new Guid(raw).ToString();
            }

            var text = System.Text.Encoding.UTF8.GetString(raw);
            if (text.Length is > 0 and <= 256 && text.All(c => !char.IsControl(c)))
            {
                return text;
            }
        }

        var dn = LdapEscaping.NormalizeDn(entry.Dn);
        return dn.Length <= 400 ? dn : "dn-sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dn)));
    }

    private void Refused(IdentityProvider provider, string operation, int code)
    {
        if (_logger is not null)
        {
            IdentityLog.DirectoryOperationRefused(_logger, provider.Id, operation, code);
        }
    }
}
