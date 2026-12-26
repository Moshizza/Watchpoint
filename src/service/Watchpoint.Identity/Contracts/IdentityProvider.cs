using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Contracts;

/// <summary>The kind of an external identity provider (spec IDN §8, §9).</summary>
public enum IdentityProviderKind
{
    /// <summary>LDAP / Active Directory: the node checks the password by binding as the user (§8).</summary>
    Ldap,

    /// <summary>OpenID Connect: authorization code + PKCE, the password never reaches the node (§9).</summary>
    Oidc,
}

/// <summary>How an external user becomes a Watchpoint user (spec IDN §8).</summary>
public enum ProvisioningMode
{
    /// <summary>The user is created at their first successful sign-in.</summary>
    Jit,

    /// <summary>Only users an administrator created beforehand (same provider and login) can sign in.</summary>
    ExistingOnly,
}

/// <summary>Transport security of an LDAP provider (spec IDN §8).</summary>
public enum LdapTlsMode
{
    /// <summary>TLS from the first byte (<c>ldaps://</c>, port 636 by default).</summary>
    Ldaps,

    /// <summary>Plain connection upgraded with the StartTLS extended operation before any bind (<c>ldap://</c>).</summary>
    StartTls,

    /// <summary>No TLS: passwords cross the network in clear. Refused unless <see cref="LdapProviderSettings.AllowInsecure"/>.</summary>
    None,
}

/// <summary>How the groups of a directory user are found (spec IDN §8).</summary>
public enum LdapGroupMembership
{
    /// <summary>The user's <c>memberOf</c> attribute (direct groups only).</summary>
    MemberOf,

    /// <summary>
    /// Active Directory nested resolution: a search of groups with the matching rule in chain
    /// (<c>member:1.2.840.113556.1.4.1941:=&lt;user DN&gt;</c>) under <see cref="LdapProviderSettings.GroupSearchBase"/>.
    /// </summary>
    NestedMemberOf,

    /// <summary>A search of groups with <see cref="LdapProviderSettings.GroupFilter"/> (<c>{dn}</c> is the user DN), e.g. OpenLDAP <c>groupOfNames</c>.</summary>
    GroupSearch,
}

/// <summary>A directory group → Watchpoint template and user groups mapping (spec IDN §8, §9; RGT §8).</summary>
/// <param name="Group">The directory group: its DN (LDAP, compared case-insensitively) or the value of the groups claim (OIDC).</param>
/// <param name="TemplateUserId">The template user whose rights are merged into the user; the first matching mapping with a template wins.</param>
/// <param name="UserGroupIds">The user groups the user is put in while they belong to <paramref name="Group"/>.</param>
public sealed record DirectoryGroupMapping(string Group, UserId? TemplateUserId, IReadOnlyList<UserGroupId> UserGroupIds);

/// <summary>Directory attributes read for a user (spec IDN §8).</summary>
/// <param name="DisplayName">Display name attribute.</param>
/// <param name="Email">E-mail attribute.</param>
/// <param name="Phone">Telephone attribute.</param>
/// <param name="Language">Preferred language attribute (kept only when it is a supported culture).</param>
/// <param name="UniqueId">
/// Attribute holding an immutable id of the entry (<c>objectGUID</c> on Active Directory, <c>entryUUID</c> on OpenLDAP);
/// when null or absent the DN is the external id.
/// </param>
public sealed record LdapAttributeMap(
    string DisplayName = "displayName",
    string Email = "mail",
    string Phone = "telephoneNumber",
    string Language = "preferredLanguage",
    string? UniqueId = "objectGUID");

/// <summary>Settings of an LDAP / Active Directory provider (spec IDN §8). The bind password is a vault secret.</summary>
/// <param name="Servers">Server URIs (<c>ldaps://host:636</c> or <c>ldap://host:389</c>), tried in order.</param>
/// <param name="Tls">Transport security.</param>
/// <param name="AllowInsecure">Must be set for <see cref="LdapTlsMode.None"/>.</param>
/// <param name="CaCertificatePem">CA certificate(s) the server chain must end in, instead of the system trust store.</param>
/// <param name="CertificatePin">Base64 SHA-256 of the server certificate's SubjectPublicKeyInfo; when set the server must present that key.</param>
/// <param name="BindDn">DN of the service account used for searches.</param>
/// <param name="UserSearchBase">Base DN of the user search (subtree).</param>
/// <param name="UserFilter">User filter; <c>{login}</c> is replaced by the login escaped per RFC 4515.</param>
/// <param name="Attributes">Attributes read.</param>
/// <param name="GroupMembership">How groups are found.</param>
/// <param name="GroupSearchBase">Base DN of group searches (<see cref="LdapGroupMembership.NestedMemberOf"/>, <see cref="LdapGroupMembership.GroupSearch"/>).</param>
/// <param name="GroupFilter">Group filter of <see cref="LdapGroupMembership.GroupSearch"/>; <c>{dn}</c> is replaced by the escaped user DN.</param>
public sealed record LdapProviderSettings(
    IReadOnlyList<string> Servers,
    LdapTlsMode Tls,
    string BindDn,
    string UserSearchBase,
    string UserFilter,
    LdapGroupMembership GroupMembership = LdapGroupMembership.MemberOf,
    LdapAttributeMap? Attributes = null,
    bool AllowInsecure = false,
    string? CaCertificatePem = null,
    string? CertificatePin = null,
    string? GroupSearchBase = null,
    string? GroupFilter = null)
{
    /// <summary>Gets the attribute map, or the defaults.</summary>
    public LdapAttributeMap EffectiveAttributes => Attributes ?? new LdapAttributeMap();
}

/// <summary>Claims read from an ID token (spec IDN §9).</summary>
/// <param name="Login">Claims tried in order for the login (first present and valid wins).</param>
/// <param name="DisplayName">Display name claim.</param>
/// <param name="Email">E-mail claim.</param>
/// <param name="Groups">Groups claim (a string array), or null when groups are not mapped.</param>
public sealed record OidcClaimMap(IReadOnlyList<string> Login, string DisplayName = "name", string Email = "email", string? Groups = null)
{
    /// <summary>The default map: login from <c>preferred_username</c>, <c>upn</c>, then <c>email</c>.</summary>
    public static readonly OidcClaimMap Default = new(["preferred_username", "upn", "email"]);
}

/// <summary>Settings of an OpenID Connect provider (spec IDN §9). The client secret, if any, is a vault secret.</summary>
/// <param name="Issuer">Issuer URL; discovery reads <c>{issuer}/.well-known/openid-configuration</c>.</param>
/// <param name="ClientId">Client id registered at the IdP.</param>
/// <param name="Scopes">Scopes requested; must contain <c>openid</c>.</param>
/// <param name="Claims">Claim mapping, or the defaults.</param>
/// <param name="ConfidentialClient">Whether the client authenticates with a secret at the token endpoint (PKCE is always used).</param>
/// <param name="AllowInsecureHttp">Allows an <c>http://</c> issuer (development and tests only).</param>
/// <param name="CallbackUrl">
/// The node's callback URL registered at the IdP (<c>https://node/api/v1/auth/oidc/callback</c>); when null the API
/// derives it from the request.
/// </param>
public sealed record OidcProviderSettings(
    string Issuer,
    string ClientId,
    IReadOnlyList<string>? Scopes = null,
    OidcClaimMap? Claims = null,
    bool ConfidentialClient = false,
    bool AllowInsecureHttp = false,
    string? CallbackUrl = null)
{
    /// <summary>Gets the scopes, or <c>openid profile email</c>.</summary>
    public IReadOnlyList<string> EffectiveScopes => Scopes is { Count: > 0 } ? Scopes : ["openid", "profile", "email"];

    /// <summary>Gets the claim map, or the defaults.</summary>
    public OidcClaimMap EffectiveClaims => Claims ?? OidcClaimMap.Default;
}

/// <summary>An external identity provider (spec IDN §8, §9; table <c>identity_providers</c>).</summary>
/// <param name="Id">The provider id.</param>
/// <param name="Name">Display name (shown on the sign-in page for OIDC).</param>
/// <param name="Kind">The kind.</param>
/// <param name="Enabled">Whether sign-ins go through it.</param>
/// <param name="Order">LDAP providers are tried in this order for unknown logins.</param>
/// <param name="Provisioning">The provisioning mode.</param>
/// <param name="Mappings">Group mappings, in order.</param>
/// <param name="Ldap">LDAP settings (kind <see cref="IdentityProviderKind.Ldap"/>).</param>
/// <param name="Oidc">OIDC settings (kind <see cref="IdentityProviderKind.Oidc"/>).</param>
/// <param name="HasSecret">Whether a secret (bind password, client secret) is stored in the vault; the value is never returned.</param>
/// <param name="Version">Row version.</param>
public sealed record IdentityProvider(
    Guid Id,
    string Name,
    IdentityProviderKind Kind,
    bool Enabled,
    int Order,
    ProvisioningMode Provisioning,
    IReadOnlyList<DirectoryGroupMapping> Mappings,
    LdapProviderSettings? Ldap,
    OidcProviderSettings? Oidc,
    bool HasSecret,
    long Version);

/// <summary>The editable part of an <see cref="IdentityProvider"/>.</summary>
/// <param name="Name">Display name, 1–128 characters.</param>
/// <param name="Kind">The kind (cannot change after creation).</param>
/// <param name="Enabled">Whether sign-ins go through it.</param>
/// <param name="Order">Order among LDAP providers (0–1000).</param>
/// <param name="Provisioning">The provisioning mode.</param>
/// <param name="Mappings">Group mappings, in order.</param>
/// <param name="Ldap">LDAP settings.</param>
/// <param name="Oidc">OIDC settings.</param>
public sealed record IdentityProviderDraft(
    string Name,
    IdentityProviderKind Kind,
    bool Enabled = true,
    int Order = 0,
    ProvisioningMode Provisioning = ProvisioningMode.Jit,
    IReadOnlyList<DirectoryGroupMapping>? Mappings = null,
    LdapProviderSettings? Ldap = null,
    OidcProviderSettings? Oidc = null);

/// <summary>
/// The external identity providers (spec IDN §8, §9). Changes need an enabled administrator (or the system), are
/// validated as a whole (field errors, <c>common.validation.failed</c>) and audited <c>identity.providerChanged</c>
/// (Sensitive). Secrets are stored in the vault and never returned.
/// </summary>
public interface IIdentityProviderStore
{
    /// <summary>Lists the providers, ordered by <see cref="IdentityProvider.Order"/> then name.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The providers.</returns>
    Task<IReadOnlyList<IdentityProvider>> ListAsync(CancellationToken ct);

    /// <summary>Gets one provider.</summary>
    /// <param name="id">The provider id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The provider, or <c>identity.provider.not_found</c>.</returns>
    Task<Result<IdentityProvider>> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Validates a draft without saving it.</summary>
    /// <param name="draft">The draft.</param>
    /// <param name="hasSecret">Whether a secret is (or will be) stored.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Success, or <c>common.validation.failed</c> with every field error.</returns>
    Task<Result> ValidateAsync(IdentityProviderDraft draft, bool hasSecret, CancellationToken ct);

    /// <summary>Creates a provider.</summary>
    /// <param name="draft">The draft.</param>
    /// <param name="secret">The bind password or client secret, stored in the vault.</param>
    /// <param name="ctx">Who changes it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The provider, or an error.</returns>
    Task<Result<IdentityProvider>> CreateAsync(IdentityProviderDraft draft, string? secret, ChangeContext ctx, CancellationToken ct);

    /// <summary>Replaces a provider's settings.</summary>
    /// <param name="id">The provider id.</param>
    /// <param name="draft">The new settings.</param>
    /// <param name="secret">A new secret, or null to keep the stored one (an empty string removes it).</param>
    /// <param name="expectedVersion">Optimistic concurrency.</param>
    /// <param name="ctx">Who changes it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The provider, or an error.</returns>
    Task<Result<IdentityProvider>> UpdateAsync(Guid id, IdentityProviderDraft draft, string? secret, long expectedVersion, ChangeContext ctx, CancellationToken ct);

    /// <summary>Deletes a provider and its secret. Its users keep their accounts, without what its mappings gave them, but can no longer sign in until moved to another provider.</summary>
    /// <param name="id">The provider id.</param>
    /// <param name="ctx">Who changes it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Success or an error.</returns>
    Task<Result> DeleteAsync(Guid id, ChangeContext ctx, CancellationToken ct);
}

/// <summary>What a directory or OIDC sign-in asks the rights module to apply (spec IDN §8, RGT §8).</summary>
/// <param name="User">The signed-in user.</param>
/// <param name="ProviderId">The provider.</param>
/// <param name="TemplateUser">The template of the first matching mapping with a template, or null.</param>
/// <param name="TemplateGroup">The directory group of that mapping.</param>
/// <param name="AddToGroups">User groups of every matching mapping.</param>
/// <param name="RemoveFromGroups">User groups the provider's mappings put the user in before and that no longer match.</param>
/// <param name="GroupsComplete">Whether the directory named all groups of the user; if not, nothing an earlier mapping gave is taken away.</param>
public sealed record DirectoryMappingRequest(
    UserId User,
    Guid ProviderId,
    UserId? TemplateUser,
    string? TemplateGroup,
    IReadOnlyList<UserGroupId> AddToGroups,
    IReadOnlyList<UserGroupId> RemoveFromGroups,
    bool GroupsComplete = true);

/// <summary>
/// Hook (implemented by RGT): applies the template rights (rights-copy engine, source "directory mapping") and the user
/// groups of the mappings that matched at sign-in, and takes away what earlier mappings gave and these do not. Called at
/// every sign-in, also without a match, and for each user of a provider that is deleted. Without it mappings are not applied
/// (log 2762).
/// </summary>
public interface IDirectoryMappingTarget
{
    /// <summary>Applies the mappings.</summary>
    /// <param name="request">What to apply.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Success, or an error (logged; the sign-in still succeeds with the rights the user already has).</returns>
    Task<Result> ApplyAsync(DirectoryMappingRequest request, CancellationToken ct);
}
