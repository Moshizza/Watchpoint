using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Audit;
using Watchpoint.Identity.Internal.Configuration;
using Watchpoint.Identity.Internal.Directory;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Identity.Internal.Providers;

/// <summary>
/// The external identity providers (spec IDN §8, §9): stored in <c>identity_providers</c> (read from the database at each
/// use, so every node of a cluster sees a change at once), secrets in the vault under <c>identity.provider.&lt;id&gt;</c>.
/// </summary>
internal sealed class IdentityProviderStore : IIdentityProviderStore
{
    internal const string SecretPrefix = "identity.provider.";
    internal const int MaxMappings = 200;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IDbContextFactory<IdentityDbContext> _dbFactory;
    private readonly IUserDirectory _users;
    private readonly TimeProvider _clock;
    private readonly IdentityAuditor _auditor;
    private readonly ISecretVault? _vault;
    private readonly UserWriteGate _gate;
    private readonly IDirectoryMappingTarget? _mappingTarget;
    private readonly ILogger<IdentityProviderStore>? _logger;

    public IdentityProviderStore(IDbContextFactory<IdentityDbContext> dbFactory, IUserDirectory users, TimeProvider clock, IdentityAuditor auditor, ISecretVault? vault = null,
        UserWriteGate? gate = null, IDirectoryMappingTarget? mappingTarget = null, ILogger<IdentityProviderStore>? logger = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _users = users ?? throw new ArgumentNullException(nameof(users));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _auditor = auditor ?? throw new ArgumentNullException(nameof(auditor));
        _vault = vault;
        _gate = gate ?? new UserWriteGate();
        _mappingTarget = mappingTarget;
        _logger = logger;
    }

    public async Task<IReadOnlyList<IdentityProvider>> ListAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.IdentityProviders.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(ToModel).OrderBy(p => p.Order).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<Result<IdentityProvider>> GetAsync(Guid id, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.IdentityProviders.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);
        return row is null ? IdentityErrors.ProviderNotFound(id) : ToModel(row);
    }

    public Task<Result> ValidateAsync(IdentityProviderDraft draft, bool hasSecret, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var fields = Validate(draft, hasSecret, IsTemplate);
        return Task.FromResult(fields.Count == 0 ? Result.Success() : Result.Failure(CommonErrors.ValidationFailed(fields)));
    }

    public async Task<Result<IdentityProvider>> CreateAsync(IdentityProviderDraft draft, string? secret, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(ctx);
        if (RequireAdministrator(ctx) is { } denied)
        {
            return denied;
        }

        var fields = Validate(draft, !string.IsNullOrEmpty(secret), IsTemplate);
        if (fields.Count > 0)
        {
            return CommonErrors.ValidationFailed(fields);
        }

        var id = Guid.NewGuid();
        Guid? secretId = null;
        if (!string.IsNullOrEmpty(secret))
        {
            var stored = await StoreSecretAsync(id, null, secret, ct).ConfigureAwait(false);
            if (!stored.TryGetValue(out var sid, out var vaultError))
            {
                return vaultError;
            }

            secretId = sid;
        }

        var now = _clock.GetUtcNow();
        var entity = new IdentityProviderEntity { Id = id, CreatedAt = now, RowVersion = 1 };
        Apply(entity, draft, now);
        entity.SecretId = secretId;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            db.IdentityProviders.Add(entity);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await AuditAsync(ctx, id, "created", ct).ConfigureAwait(false);
        return ToModel(entity);
    }

    public async Task<Result<IdentityProvider>> UpdateAsync(Guid id, IdentityProviderDraft draft, string? secret, long expectedVersion, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(ctx);
        if (RequireAdministrator(ctx) is { } denied)
        {
            return denied;
        }

        // No user changes between the check of the last administrator and the write (as in a publish, spec IDN §4.1).
        using var lease = await _gate.EnterAsync(ct).ConfigureAwait(false);
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var entity = await db.IdentityProviders.AsTracking().FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);
        if (entity is null)
        {
            return IdentityErrors.ProviderNotFound(id);
        }

        if (entity.RowVersion != expectedVersion)
        {
            return IdentityErrors.VersionConflict();
        }

        var fields = new List<FieldError>();
        if (!string.Equals(entity.Kind, draft.Kind.ToString(), StringComparison.Ordinal))
        {
            fields.Add(FieldError.Create("/kind", CommonErrorCodes.ValueNotAllowed));
        }

        // The stored secret stays with its servers and its account: others ask for it again (spec IDN §8.1).
        if (secret is null && entity.SecretId is not null && !SameTarget(ToModel(entity), draft))
        {
            secret = string.Empty;
        }

        var willHaveSecret = secret is null ? entity.SecretId is not null : secret.Length > 0;
        fields.AddRange(Validate(draft, willHaveSecret, IsTemplate));
        if (fields.Count > 0)
        {
            return CommonErrors.ValidationFailed(fields);
        }

        if (await LocksOutAsync(db, providers => providers[id] = providers[id] with { Enabled = draft.Enabled }, ct).ConfigureAwait(false))
        {
            return IdentityErrors.LastAdministrator();
        }

        if (secret is { Length: > 0 })
        {
            var stored = await StoreSecretAsync(id, entity.SecretId, secret, ct).ConfigureAwait(false);
            if (!stored.TryGetValue(out var sid, out var vaultError))
            {
                return vaultError;
            }

            entity.SecretId = sid;
        }
        else if (secret is { Length: 0 } && entity.SecretId is { } old)
        {
            await DeleteSecretAsync(id, old, ct).ConfigureAwait(false);
            entity.SecretId = null;
        }

        var now = _clock.GetUtcNow();
        Apply(entity, draft, now);
        entity.RowVersion++;
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Error.Code.Value == "storage.concurrency.conflict")
        {
            return IdentityErrors.VersionConflict();
        }
        catch (DbUpdateConcurrencyException)
        {
            return IdentityErrors.VersionConflict();
        }

        await AuditAsync(ctx, id, "updated", ct).ConfigureAwait(false);
        return ToModel(entity);
    }

    public async Task<Result> DeleteAsync(Guid id, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (RequireAdministrator(ctx) is { } denied)
        {
            return denied;
        }

        // No user changes between the check of the last administrator and the write (as in a publish, spec IDN §4.1).
        List<ExternalIdentityEntity> links;
        using (await _gate.EnterAsync(ct).ConfigureAwait(false))
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var entity = await db.IdentityProviders.AsTracking().FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);
            if (entity is null)
            {
                return IdentityErrors.ProviderNotFound(id);
            }

            if (await LocksOutAsync(db, providers => providers.Remove(id), ct).ConfigureAwait(false))
            {
                return IdentityErrors.LastAdministrator();
            }

            links = await db.ExternalIdentities.AsNoTracking().Where(e => e.ProviderId == id).ToListAsync(ct).ConfigureAwait(false);
            db.IdentityProviders.Remove(entity);
            await db.ExternalIdentities.Where(e => e.ProviderId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (entity.SecretId is { } secretId)
            {
                await DeleteSecretAsync(id, secretId, ct).ConfigureAwait(false);
            }
        }

        await AuditAsync(ctx, id, "deleted", ct).ConfigureAwait(false);
        await TakeMappedRightsAsync(id, links).ConfigureAwait(false);
        return Result.Success();
    }

    // Its users never sign in through it again, so what its mappings gave them goes now (spec IDN §8). The provider is gone
    // already: nothing cancels this half way.
    private async Task TakeMappedRightsAsync(Guid id, List<ExternalIdentityEntity> links)
    {
        if (_mappingTarget is null)
        {
            return;
        }

        var provider = id.ToString();
        foreach (var link in links.Where(l => _users.Get(l.UserId).TryGetValue(out var user, out _) && string.Equals(user.ExternalProvider, provider, StringComparison.OrdinalIgnoreCase)))
        {
            var groups = (JsonSerializer.Deserialize<List<Guid>>(link.MappedGroupsJson) ?? []).Select(UserGroupId.From).ToList();
            var taken = await _mappingTarget.ApplyAsync(new DirectoryMappingRequest(link.UserId, id, null, null, [], groups), CancellationToken.None).ConfigureAwait(false);
            if (!taken.IsSuccess && _logger is not null)
            {
                IdentityLog.MappingsNotApplied(_logger, id, link.UserId.Value, taken.Error.Code.Value);
            }
        }
    }

    /// <summary>Reads the provider's secret from the vault for the duration of <paramref name="use"/> only (spec IDN-U-049).</summary>
    internal async Task<Result<T>> UseSecretAsync<T>(IdentityProvider provider, string purpose, Func<string, T> use, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var secretId = await db.IdentityProviders.Where(p => p.Id == provider.Id).Select(p => p.SecretId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (secretId is null || _vault is null)
        {
            return ProviderSecretUnavailable();
        }

        var read = await _vault.ReadAsync(SecretId.From(secretId.Value), Owner(provider.Id), purpose, ct).ConfigureAwait(false);
        if (!read.TryGetValue(out var value, out _))
        {
            return ProviderSecretUnavailable();
        }

        using (value)
        {
            return value.UseAsString(use);
        }
    }

    /// <summary>
    /// Whether a stored secret goes where it was stored for (spec IDN §8.1): the same servers or fewer, the same account and no other way of
    /// protecting the connection.
    /// </summary>
    internal static bool SameTarget(IdentityProvider saved, IdentityProviderDraft draft) => (saved.Ldap, draft.Ldap, saved.Oidc, draft.Oidc) switch
    {
        ({ } a, { } b, _, _) => (b.Servers ?? []).All(s => a.Servers.Contains(s, StringComparer.OrdinalIgnoreCase)) && a.Tls == b.Tls && a.AllowInsecure == b.AllowInsecure
            && Same(a.CaCertificatePem, b.CaCertificatePem) && Same(a.CertificatePin, b.CertificatePin) && Same(a.BindDn, b.BindDn),
        (_, _, { } a, { } b) => Same(a.Issuer, b.Issuer) && Same(a.ClientId, b.ClientId) && a.AllowInsecureHttp == b.AllowInsecureHttp,
        _ => false,
    };

    private static bool Same(string? a, string? b) => string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.Ordinal);

    internal static Error ProviderSecretUnavailable() => Error.Unavailable("identity.provider.secret_unavailable");

    internal static SecretOwner Owner(Guid providerId) => new(Mfa.MfaService.ModuleOwner, providerId);

    internal Error? RequireAdministrator(ChangeContext ctx)
    {
        // Providers decide who may sign in and which rights directory users receive: administrators only (or the system).
        if (ctx.Actor is { } actor && (!_users.Get(actor).TryGetValue(out var user, out _) || !user.Enabled || !user.Administrator))
        {
            return IdentityErrors.AdminRequired();
        }

        return null;
    }

    /// <summary>U3 (<see cref="AdministratorRule"/>) for the change of one provider.</summary>
    private async Task<bool> LocksOutAsync(IdentityDbContext db, Action<Dictionary<Guid, ProviderState>> change, CancellationToken ct)
    {
        var (administrators, before) = await AdministratorRule.LoadAsync(db, ct).ConfigureAwait(false);
        var after = new Dictionary<Guid, ProviderState>(before);
        change(after);
        return AdministratorRule.LocksOut(administrators.Values, before, administrators.Values, after, _clock.GetUtcNow());
    }

    internal async Task<Result<Guid>> StoreSecretAsync(Guid providerId, Guid? existing, string secret, CancellationToken ct)
    {
        if (_vault is null)
        {
            return ProviderSecretUnavailable();
        }

        var bytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            if (existing is { } id)
            {
                var replaced = await _vault.ReplaceAsync(SecretId.From(id), Owner(providerId), bytes, null, ct).ConfigureAwait(false);
                if (replaced.IsSuccess)
                {
                    return id;
                }
            }

            var created = await _vault.CreateAsync(SecretPrefix + providerId.ToString("N") + "." + Guid.NewGuid().ToString("N")[..8], SecretKind.Password, Owner(providerId), bytes, null, ct).ConfigureAwait(false);
            return created.TryGetValue(out var secretId, out var error) ? secretId.Value : error;
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    internal async Task DeleteSecretAsync(Guid providerId, Guid secretId, CancellationToken ct)
    {
        if (_vault is not null)
        {
            await _vault.DeleteAsync(SecretId.From(secretId), Owner(providerId), ct).ConfigureAwait(false);
        }
    }

    private ValueTask AuditAsync(ChangeContext ctx, Guid providerId, string action, CancellationToken ct) =>
        _auditor.RecordAsync("identity.providerChanged", IdentityAuditOutcome.Success, ctx.Actor, null, IdentityAuditSeverity.Sensitive, ct, null,
            ("providerId", providerId.ToString()), ("action", action), ("origin", ctx.Origin));

    internal static void Apply(IdentityProviderEntity entity, IdentityProviderDraft draft, DateTimeOffset now)
    {
        entity.Name = draft.Name.Trim();
        entity.Kind = draft.Kind.ToString();
        entity.Enabled = draft.Enabled;
        entity.SortOrder = draft.Order;
        entity.Provisioning = draft.Provisioning.ToString();
        entity.MappingsJson = JsonSerializer.Serialize(draft.Mappings ?? [], Json);
        entity.SettingsJson = draft.Kind == IdentityProviderKind.Ldap
            ? JsonSerializer.Serialize(draft.Ldap, Json)
            : JsonSerializer.Serialize(draft.Oidc, Json);
        entity.UpdatedAt = now;
    }

    internal static IdentityProvider ToModel(IdentityProviderEntity e)
    {
        var kind = Enum.Parse<IdentityProviderKind>(e.Kind);
        return new IdentityProvider(
            e.Id,
            e.Name,
            kind,
            e.Enabled,
            e.SortOrder,
            Enum.Parse<ProvisioningMode>(e.Provisioning),
            JsonSerializer.Deserialize<List<DirectoryGroupMapping>>(e.MappingsJson, Json) ?? [],
            kind == IdentityProviderKind.Ldap ? JsonSerializer.Deserialize<LdapProviderSettings>(e.SettingsJson, Json) : null,
            kind == IdentityProviderKind.Oidc ? JsonSerializer.Deserialize<OidcProviderSettings>(e.SettingsJson, Json) : null,
            e.SecretId is not null,
            e.RowVersion);
    }

    // Every problem at once (spec IDN-U-050), as field errors with JSON pointer paths.
    internal static List<FieldError> Validate(IdentityProviderDraft draft, bool hasSecret, Func<UserId, bool> isTemplate)
    {
        var fields = new List<FieldError>();
        if (string.IsNullOrWhiteSpace(draft.Name))
        {
            fields.Add(FieldError.Create("/name", CommonErrorCodes.ValueRequired));
        }
        else if (draft.Name.Trim().Length > 128)
        {
            fields.Add(FieldError.Create("/name", CommonErrorCodes.ValueTooLong, ("max", 128)));
        }

        if (!Enum.IsDefined(draft.Kind))
        {
            fields.Add(FieldError.Create("/kind", CommonErrorCodes.ValueNotAllowed));
        }

        if (!Enum.IsDefined(draft.Provisioning))
        {
            fields.Add(FieldError.Create("/provisioning", CommonErrorCodes.ValueNotAllowed));
        }

        if (draft.Order is < 0 or > 1000)
        {
            fields.Add(FieldError.Create("/order", CommonErrorCodes.ValueOutOfRange, ("min", 0), ("max", 1000)));
        }

        ValidateMappings(draft, isTemplate, fields);

        switch (draft.Kind)
        {
            case IdentityProviderKind.Ldap:
                if (draft.Oidc is not null)
                {
                    fields.Add(FieldError.Create("/oidc", CommonErrorCodes.ValueNotAllowed));
                }

                if (draft.Ldap is null)
                {
                    fields.Add(FieldError.Create("/ldap", CommonErrorCodes.ValueRequired));
                }
                else
                {
                    ValidateLdap(draft.Ldap, fields);
                    if (!hasSecret)
                    {
                        // The bind password of the service account.
                        fields.Add(FieldError.Create("/secret", CommonErrorCodes.ValueRequired));
                    }
                }

                break;
            case IdentityProviderKind.Oidc:
                if (draft.Ldap is not null)
                {
                    fields.Add(FieldError.Create("/ldap", CommonErrorCodes.ValueNotAllowed));
                }

                if (draft.Oidc is null)
                {
                    fields.Add(FieldError.Create("/oidc", CommonErrorCodes.ValueRequired));
                }
                else
                {
                    ValidateOidc(draft.Oidc, fields);
                    if (draft.Oidc.ConfidentialClient && !hasSecret)
                    {
                        fields.Add(FieldError.Create("/secret", CommonErrorCodes.ValueRequired));
                    }
                    else if (!draft.Oidc.ConfidentialClient && hasSecret)
                    {
                        fields.Add(FieldError.Create("/secret", CommonErrorCodes.ValueNotAllowed));
                    }
                }

                break;
        }

        return fields;
    }

    private bool IsTemplate(UserId id) => _users.Get(id).TryGetValue(out var user, out _) && user.Kind == UserKind.Template;

    private static void ValidateMappings(IdentityProviderDraft draft, Func<UserId, bool> isTemplate, List<FieldError> fields)
    {
        var mappings = draft.Mappings ?? [];
        if (mappings.Count > MaxMappings)
        {
            fields.Add(FieldError.Create("/mappings", CommonErrorCodes.ValueOutOfRange, ("max", MaxMappings)));
            return;
        }

        for (var i = 0; i < mappings.Count; i++)
        {
            var m = mappings[i];
            var path = $"/mappings/{i}";
            if (m is null)
            {
                fields.Add(FieldError.Create(path, CommonErrorCodes.ValueRequired));
                continue;
            }

            if (string.IsNullOrWhiteSpace(m.Group) || m.Group.Length > 1024)
            {
                fields.Add(FieldError.Create(path + "/group", CommonErrorCodes.ValueRequired));
            }
            else if (draft.Kind == IdentityProviderKind.Ldap && !LdapEscaping.IsValidDn(m.Group))
            {
                fields.Add(FieldError.Create(path + "/group", CommonErrorCodes.ValueInvalidFormat));
            }

            if (m.TemplateUserId is null && (m.UserGroupIds is null || m.UserGroupIds.Count == 0))
            {
                // A mapping that grants nothing is a mistake.
                fields.Add(FieldError.Create(path, ErrorCode.FromTrusted("identity.provider.mapping_empty")));
            }

            if (m.TemplateUserId is { } template && !isTemplate(template))
            {
                fields.Add(FieldError.Create(path + "/templateUserId", ErrorCode.FromTrusted("identity.provider.template_invalid")));
            }
        }
    }

    private static void ValidateLdap(LdapProviderSettings ldap, List<FieldError> fields)
    {
        if (!Enum.IsDefined(ldap.Tls))
        {
            fields.Add(FieldError.Create("/ldap/tls", CommonErrorCodes.ValueNotAllowed));
        }
        else if (ldap.Tls == LdapTlsMode.None && !ldap.AllowInsecure)
        {
            // Passwords would cross the network in clear (spec IDN §8, IDN-U-039).
            fields.Add(FieldError.Create("/ldap/tls", ErrorCode.FromTrusted("identity.provider.insecure_transport")));
        }

        if (ldap.Servers is not { Count: > 0 } || ldap.Servers.Count > 10)
        {
            fields.Add(FieldError.Create("/ldap/servers", CommonErrorCodes.ValueRequired));
        }
        else
        {
            for (var i = 0; i < ldap.Servers.Count; i++)
            {
                if (!Uri.TryCreate(ldap.Servers[i], UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) ||
                    (uri.AbsolutePath is not ("/" or "")) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo) ||
                    !(uri.Scheme == "ldaps" ? ldap.Tls == LdapTlsMode.Ldaps : uri.Scheme == "ldap" && ldap.Tls != LdapTlsMode.Ldaps))
                {
                    // ldaps:// goes with Tls=ldaps, ldap:// with startTls or none.
                    fields.Add(FieldError.Create($"/ldap/servers/{i}", CommonErrorCodes.ValueInvalidFormat));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(ldap.CaCertificatePem))
        {
            try
            {
                var collection = new X509Certificate2Collection();
                collection.ImportFromPem(ldap.CaCertificatePem);
                var count = collection.Count;
                foreach (var c in collection)
                {
                    c.Dispose();
                }

                if (count == 0)
                {
                    fields.Add(FieldError.Create("/ldap/caCertificatePem", ErrorCode.FromTrusted("identity.provider.certificate_invalid")));
                }
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                fields.Add(FieldError.Create("/ldap/caCertificatePem", ErrorCode.FromTrusted("identity.provider.certificate_invalid")));
            }
        }

        if (ldap.CertificatePin is { } pin)
        {
            Span<byte> buffer = stackalloc byte[32];
            if (!Convert.TryFromBase64String(pin, buffer, out var written) || written != 32)
            {
                fields.Add(FieldError.Create("/ldap/certificatePin", CommonErrorCodes.ValueInvalidFormat));
            }
        }

        if (!LdapEscaping.IsValidDn(ldap.BindDn))
        {
            fields.Add(FieldError.Create("/ldap/bindDn", CommonErrorCodes.ValueInvalidFormat));
        }

        if (!LdapEscaping.IsValidDn(ldap.UserSearchBase))
        {
            fields.Add(FieldError.Create("/ldap/userSearchBase", CommonErrorCodes.ValueInvalidFormat));
        }

        if (string.IsNullOrEmpty(ldap.UserFilter) || !ldap.UserFilter.Contains("{login}", StringComparison.Ordinal) ||
            !LdapFilter.TryParse(ldap.UserFilter.Replace("{login}", "x", StringComparison.Ordinal), out _))
        {
            fields.Add(FieldError.Create("/ldap/userFilter", CommonErrorCodes.ValueInvalidFormat));
        }

        if (!Enum.IsDefined(ldap.GroupMembership))
        {
            fields.Add(FieldError.Create("/ldap/groupMembership", CommonErrorCodes.ValueNotAllowed));
        }
        else if (ldap.GroupMembership != LdapGroupMembership.MemberOf && !LdapEscaping.IsValidDn(ldap.GroupSearchBase))
        {
            fields.Add(FieldError.Create("/ldap/groupSearchBase", CommonErrorCodes.ValueRequired));
        }

        if (ldap.GroupMembership == LdapGroupMembership.GroupSearch &&
            (string.IsNullOrEmpty(ldap.GroupFilter) || !ldap.GroupFilter.Contains("{dn}", StringComparison.Ordinal) ||
             !LdapFilter.TryParse(ldap.GroupFilter.Replace("{dn}", "x", StringComparison.Ordinal), out _)))
        {
            fields.Add(FieldError.Create("/ldap/groupFilter", CommonErrorCodes.ValueInvalidFormat));
        }

        var attributes = ldap.EffectiveAttributes;
        foreach (var (name, value) in new[] { ("displayName", attributes.DisplayName), ("email", attributes.Email), ("phone", attributes.Phone), ("language", attributes.Language), ("uniqueId", attributes.UniqueId) })
        {
            if (value is not null && (value.Length is 0 or > 64 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ';')))
            {
                fields.Add(FieldError.Create("/ldap/attributes/" + name, CommonErrorCodes.ValueInvalidFormat));
            }
        }
    }

    private static void ValidateOidc(OidcProviderSettings oidc, List<FieldError> fields)
    {
        if (!Uri.TryCreate(oidc.Issuer, UriKind.Absolute, out var issuer) || !string.IsNullOrEmpty(issuer.Query) || !string.IsNullOrEmpty(issuer.Fragment) ||
            !string.IsNullOrEmpty(issuer.UserInfo))
        {
            fields.Add(FieldError.Create("/oidc/issuer", CommonErrorCodes.ValueInvalidFormat));
        }
        else if (issuer.Scheme != Uri.UriSchemeHttps && !(issuer.Scheme == Uri.UriSchemeHttp && oidc.AllowInsecureHttp))
        {
            fields.Add(FieldError.Create("/oidc/issuer", ErrorCode.FromTrusted("identity.provider.insecure_transport")));
        }

        if (string.IsNullOrWhiteSpace(oidc.ClientId) || oidc.ClientId.Length > 256)
        {
            fields.Add(FieldError.Create("/oidc/clientId", CommonErrorCodes.ValueRequired));
        }

        var scopes = oidc.EffectiveScopes;
        if (!scopes.Contains("openid", StringComparer.Ordinal) || scopes.Any(s => string.IsNullOrEmpty(s) || s.Length > 64 || s.Any(c => c <= ' ' || c is '"' or '\\' or (char)0x7f)))
        {
            fields.Add(FieldError.Create("/oidc/scopes", CommonErrorCodes.ValueInvalidFormat));
        }

        var claims = oidc.EffectiveClaims;
        if (claims.Login is not { Count: > 0 } || claims.Login.Any(string.IsNullOrWhiteSpace))
        {
            fields.Add(FieldError.Create("/oidc/claims/login", CommonErrorCodes.ValueRequired));
        }

        if (oidc.CallbackUrl is { } callback &&
            (!Uri.TryCreate(callback, UriKind.Absolute, out var cb) || (cb.Scheme != Uri.UriSchemeHttps && !(cb.Scheme == Uri.UriSchemeHttp && oidc.AllowInsecureHttp)) ||
             !string.IsNullOrEmpty(cb.Query) || !string.IsNullOrEmpty(cb.Fragment)))
        {
            fields.Add(FieldError.Create("/oidc/callbackUrl", CommonErrorCodes.ValueInvalidFormat));
        }
    }
}
