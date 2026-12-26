using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Directory;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Identity.Internal.Providers;

/// <summary>An authenticated external account (directory entry or ID token), before it becomes a Watchpoint user.</summary>
/// <param name="ExternalId">Immutable id at the provider (objectGUID / entryUUID / DN; OIDC <c>sub</c>).</param>
/// <param name="Login">The login.</param>
/// <param name="DisplayName">Display name.</param>
/// <param name="Email">E-mail.</param>
/// <param name="Phone">Telephone.</param>
/// <param name="Language">Preferred language (any form; kept when it maps to a supported culture).</param>
/// <param name="Groups">Directory group DNs or groups claim values.</param>
/// <param name="GroupsComplete">False when the directory said that there are more groups than it named: then nothing is taken away.</param>
internal sealed record ExternalAccount(string ExternalId, string Login, string? DisplayName, string? Email, string? Phone, string? Language, IReadOnlyList<string> Groups,
    bool GroupsComplete = true);

/// <summary>
/// Turns an authenticated external account into a Watchpoint user (spec IDN §8, §9): finds it by its external id, links
/// an account an administrator prepared, or creates it (JIT); refreshes its attributes; applies the group mappings.
/// An external account never takes over an account of another source or provider.
/// </summary>
internal sealed class ExternalAccountProvisioner
{
    private readonly IDbContextFactory<IdentityDbContext> _dbFactory;
    private readonly IUserDirectory _users;
    private readonly TimeProvider _clock;
    private readonly IDirectoryMappingTarget? _mappingTarget;
    private readonly ILogger? _logger;

    public ExternalAccountProvisioner(IDbContextFactory<IdentityDbContext> dbFactory, IUserDirectory users, TimeProvider clock, IDirectoryMappingTarget? mappingTarget = null,
        ILogger<ExternalAccountProvisioner>? logger = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _users = users ?? throw new ArgumentNullException(nameof(users));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _mappingTarget = mappingTarget;
        _logger = logger;
    }

    /// <summary>Provisions the account and applies the mappings.</summary>
    /// <returns>The user, <c>invalid_credentials</c> (existingOnly and unknown), <c>identity.external.account_conflict</c>, or a creation error.</returns>
    public async Task<Result<User>> ProvisionAsync(IdentityProvider provider, ExternalAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(account);
        var source = provider.Kind == IdentityProviderKind.Ldap ? AuthSource.Directory : AuthSource.Oidc;

        // Two first sign-ins at once can race on the creation: the loser finds the winner's user on the second pass.
        var result = await FindOrCreateAsync(provider, source, account, ct).ConfigureAwait(false);
        if (!result.IsSuccess && result.Error.Code.Value is "identity.user.login_taken" or "identity.external.account_conflict" or "storage.concurrency.conflict")
        {
            result = await FindOrCreateAsync(provider, source, account, ct).ConfigureAwait(false);
        }

        if (!result.TryGetValue(out var user, out var error))
        {
            return error;
        }

        await ApplyMappingsAsync(provider, account, user, ct).ConfigureAwait(false);
        return user;
    }

    private async Task<Result<User>> FindOrCreateAsync(IdentityProvider provider, AuthSource source, ExternalAccount account, CancellationToken ct)
    {
        var providerKey = provider.Id.ToString();
        UserId? linked;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            linked = await db.ExternalIdentities.AsNoTracking()
                .Where(e => e.ProviderId == provider.Id && e.ExternalId == account.ExternalId)
                .Select(e => (UserId?)e.UserId)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        }

        if (linked is { } linkedId && _users.Get(linkedId).TryGetValue(out var known, out _))
        {
            if (!BelongsTo(known, source, providerKey))
            {
                // The account was moved to another source by an administrator: the link no longer counts.
                return Conflict(provider, known);
            }

            return await RefreshAsync(provider, known, account, ct).ConfigureAwait(false);
        }

        if (_users.FindByLogin(account.Login).TryGetValue(out var byLogin, out _))
        {
            // An account prepared by an administrator for this provider (existingOnly, or JIT with pre-created users)
            // is linked; anything else — a local account, another provider's, a template — is never taken over.
            if (!BelongsTo(byLogin, source, providerKey) ||
                (!string.IsNullOrEmpty(byLogin.ExternalId) && !string.Equals(byLogin.ExternalId, account.ExternalId, StringComparison.Ordinal)))
            {
                return Conflict(provider, byLogin);
            }

            var link = await LinkAsync(provider, account, byLogin.Id, ct).ConfigureAwait(false);
            if (!link.IsSuccess)
            {
                return link.Error;
            }

            Log(provider, "linked", byLogin.Id);
            return await RefreshAsync(provider, byLogin, account, ct).ConfigureAwait(false);
        }

        if (provider.Provisioning == ProvisioningMode.ExistingOnly)
        {
            return IdentityErrors.InvalidCredentials();
        }

        var created = await _users.CreateAsync(
            new NewUser(
                Login: account.Login,
                DisplayName: Clip(account.DisplayName, 128) ?? account.Login,
                Email: Clip(account.Email, 256),
                Phone: Clip(account.Phone, 64),
                Language: Language(account.Language) ?? "en",
                Kind: UserKind.Person,
                AuthSource: source,
                ExternalId: account.ExternalId,
                ExternalProvider: providerKey),
            null,
            new ChangeContext(null, source == AuthSource.Directory ? "directory" : "oidc"),
            ct).ConfigureAwait(false);
        if (!created.TryGetValue(out var userId, out var createError))
        {
            return createError;
        }

        var linkCreated = await LinkAsync(provider, account, userId, ct).ConfigureAwait(false);
        if (!linkCreated.IsSuccess)
        {
            return linkCreated.Error;
        }

        Log(provider, "created", userId);
        return _users.Get(userId);
    }

    private static bool BelongsTo(User user, AuthSource source, string providerKey) =>
        user.Kind is UserKind.Person or UserKind.Federation && user.AuthSource == source &&
        string.Equals(user.ExternalProvider, providerKey, StringComparison.OrdinalIgnoreCase);

    private Error Conflict(IdentityProvider provider, User user)
    {
        if (_logger is not null)
        {
            IdentityLog.ExternalAccountConflict(_logger, provider.Id, user.Id.Value);
        }

        return IdentityErrors.AccountConflict();
    }

    private async Task<Result> LinkAsync(IdentityProvider provider, ExternalAccount account, UserId userId, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            db.ExternalIdentities.Add(new ExternalIdentityEntity
            {
                Id = Guid.NewGuid(),
                ProviderId = provider.Id,
                ExternalId = account.ExternalId,
                UserId = userId,
                CreatedAt = _clock.GetUtcNow(),
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result.Success();
        }
        catch (StorageException ex)
        {
            return ex.Error;
        }
        catch (DbUpdateException)
        {
            return IdentityErrors.AccountConflict(); // a concurrent first sign-in won the race: the retry finds its link
        }
    }

    // Directory attributes win at every sign-in (spec IDN-I-011); a failed write is logged, never fatal.
    private async Task<Result<User>> RefreshAsync(IdentityProvider provider, User user, ExternalAccount account, CancellationToken ct)
    {
        var displayName = Clip(account.DisplayName, 128);
        var email = Clip(account.Email, 256);
        var phone = Clip(account.Phone, 64);
        var language = Language(account.Language);
        var update = new UserUpdate(
            DisplayName: displayName is not null && displayName != user.DisplayName ? displayName : null,
            Email: email is not null && email != user.Email ? email : null,
            Phone: phone is not null && phone != user.Phone ? phone : null,
            Language: language is not null && language != user.Language ? language : null,
            ExternalId: user.ExternalId != account.ExternalId ? account.ExternalId : null);
        if (update is { DisplayName: null, Email: null, Phone: null, Language: null, ExternalId: null })
        {
            return user;
        }

        var updated = await _users.UpdateAsync(user.Id, update, user.Version, new ChangeContext(null, user.AuthSource == AuthSource.Directory ? "directory" : "oidc"), ct).ConfigureAwait(false);
        if (!updated.IsSuccess && _logger is not null)
        {
            IdentityLog.MappingsNotApplied(_logger, provider.Id, user.Id.Value, updated.Error.Code.Value);
        }

        return _users.Get(user.Id).TryGetValue(out var fresh, out _) ? fresh : user;
    }

    /// <summary>The positions of the mappings for a group of the person: DNs are compared normalised, claims exactly.</summary>
    internal static IReadOnlyList<int> Matching(IdentityProviderKind kind, IReadOnlyList<DirectoryGroupMapping> mappings, IReadOnlyList<string> groups)
    {
        var known = new HashSet<string>(groups, kind == IdentityProviderKind.Ldap ? DnComparer.Instance : StringComparer.Ordinal);
        return [.. Enumerable.Range(0, mappings.Count).Where(i => known.Contains(mappings[i].Group))];
    }

    private async Task ApplyMappingsAsync(IdentityProvider provider, ExternalAccount account, User user, CancellationToken ct)
    {
        var matching = Matching(provider.Kind, provider.Mappings, account.Groups).Select(i => provider.Mappings[i]).ToList();
        var template = matching.FirstOrDefault(m => m.TemplateUserId is not null);
        var add = matching.SelectMany(m => m.UserGroupIds ?? []).Distinct().ToList();

        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        // Also the links of a provider the user was moved from: what its mappings gave goes with the first sign-in here.
        var links = await db.ExternalIdentities.AsTracking().Where(e => e.UserId == user.Id).ToListAsync(ct).ConfigureAwait(false);
        var link = links.Find(e => e.ProviderId == provider.Id);
        var previous = links.SelectMany(e => JsonSerializer.Deserialize<List<Guid>>(e.MappedGroupsJson) ?? []).Distinct();
        var gone = previous.Select(UserGroupId.From).Except(add).ToList();
        var remove = account.GroupsComplete ? gone : [];

        var applied = true;
        if (_mappingTarget is null)
        {
            if (template is not null || add.Count > 0 || remove.Count > 0)
            {
                applied = false;
                if (_logger is not null)
                {
                    IdentityLog.MappingsNotApplied(_logger, provider.Id, user.Id.Value, "no_rights_module");
                }
            }
        }
        else
        {
            var result = await _mappingTarget.ApplyAsync(
                new DirectoryMappingRequest(user.Id, provider.Id, template?.TemplateUserId, template?.Group, add, remove, account.GroupsComplete), ct).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                applied = false;
                if (_logger is not null)
                {
                    IdentityLog.MappingsNotApplied(_logger, provider.Id, user.Id.Value, result.Error.Code.Value);
                }
            }
        }

        if (link is not null)
        {
            if (_mappingTarget is not null)
            {
                // What could not be taken away now is taken away another time.
                List<UserGroupId> mapped = applied && account.GroupsComplete ? add : [.. add, .. gone];
                links.ForEach(e => e.MappedGroupsJson = "[]");
                link.MappedGroupsJson = JsonSerializer.Serialize(mapped.Select(g => g.Value));
            }

            link.LastSignInAt = _clock.GetUtcNow();
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (StorageException)
            {
                // Bookkeeping only; the next sign-in recomputes the groups.
            }
        }
    }

    private void Log(IdentityProvider provider, string action, UserId user)
    {
        if (_logger is not null)
        {
            IdentityLog.ExternalUserProvisioned(_logger, provider.Id, action, user.Value);
        }
    }

    private static string? Clip(string? value, int max)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    // "fr-FR", "fr_CA", "FR" → "fr" when supported.
    internal static string? Language(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var neutral = value.Trim().Split('-', '_', ',', ';')[0].ToLowerInvariant();
        return SupportedCultures.IsSupported(neutral) ? neutral : null;
    }

    private sealed class DnComparer : IEqualityComparer<string>
    {
        public static readonly DnComparer Instance = new();

        public bool Equals(string? x, string? y) =>
            x is not null && y is not null && string.Equals(LdapEscaping.NormalizeDn(x), LdapEscaping.NormalizeDn(y), StringComparison.Ordinal);

        public int GetHashCode(string obj) => LdapEscaping.NormalizeDn(obj).GetHashCode(StringComparison.Ordinal);
    }
}
