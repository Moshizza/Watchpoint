using System.Text.RegularExpressions;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Providers;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Internal.Configuration;

/// <summary>What the rules look at in an account, deleted ones included.</summary>
internal sealed record AccountState(UserId Id, string Login, UserKind Kind, bool Enabled, bool Administrator, AuthSource AuthSource, string? ExternalId,
    string? ExternalProvider, DateTimeOffset? ValidFrom, DateTimeOffset? ValidUntil, bool HasPassword, DateTimeOffset? DeletedAt, long Version)
{
    public Privileges Privileges => new(Administrator, Enabled, Kind, AuthSource, ExternalId, ExternalProvider);

    public string LoginNorm => Login.ToLowerInvariant();

    public bool External => AuthSource is AuthSource.Directory or AuthSource.Oidc;

    public bool UsesProvider(Guid provider) => External && string.Equals(ExternalProvider, provider.ToString(), StringComparison.OrdinalIgnoreCase);

    public static AccountState Of(UserEntity e)
    {
        var user = UserDirectory.MapToUser(e);
        return new AccountState(e.Id, e.Login, user.Kind, e.Enabled, e.Administrator, user.AuthSource, e.ExternalId, e.ExternalProvider, e.ValidFrom, e.ValidUntil,
            !string.IsNullOrEmpty(e.PasswordHash), e.DeletedAt, UserDocumentVersion.Of(user));
    }
}

/// <summary>What the rules look at in a provider.</summary>
internal sealed record ProviderState(Guid Id, IdentityProviderKind Kind, bool Enabled, bool HasSecret, long Version)
{
    public static ProviderState Of(IdentityProviderEntity e) => new(e.Id, Enum.Parse<IdentityProviderKind>(e.Kind), e.Enabled, e.SecretId is not null, e.RowVersion);
}

/// <summary>
/// The rules U1–U9 (spec IDN §4) and those of the providers (§8, §9) for a set of changes, checked on the state after all of them. The same code
/// checks a draft and, in the publish transaction, what is about to be written.
/// </summary>
internal sealed partial class IdentityRules
{
    private static readonly TimeSpan _loginReuse = TimeSpan.FromDays(30);

    private readonly IReadOnlyDictionary<UserId, AccountState> _before;
    private readonly IReadOnlyDictionary<Guid, ProviderState> _providersBefore;
    private readonly Dictionary<UserId, AccountState> _after;
    private readonly Dictionary<Guid, ProviderState> _providersAfter;
    private readonly ILookup<string, AccountState> _logins;
    private readonly UserId? _actor;
    private readonly bool _administrator;
    private readonly DateTimeOffset _now;
    private readonly List<IdentityFinding> _findings = [];

    private IdentityRules(IReadOnlyList<IdentityChange> changes, IReadOnlyDictionary<UserId, AccountState> users, IReadOnlyDictionary<Guid, ProviderState> providers, UserId? actor, DateTimeOffset now)
    {
        _before = users;
        _providersBefore = providers;
        _actor = actor;
        _now = now;

        // The system (no acting user) may do everything an administrator may.
        _administrator = actor is not { } id || users.TryGetValue(id, out var acting) && PrivilegeRules.ActsAsAdministrator(acting.Administrator, acting.Enabled, acting.DeletedAt);
        _after = new Dictionary<UserId, AccountState>(users);
        _providersAfter = new Dictionary<Guid, ProviderState>(providers);
        foreach (var change in changes)
        {
            switch (change)
            {
                case IdentityChange.SaveUser save:
                    _after[save.Id] = After(save);
                    break;
                case IdentityChange.DeleteUser delete when _after.TryGetValue(delete.Id, out var doomed):
                    _after[delete.Id] = doomed with { DeletedAt = now };
                    break;
                case IdentityChange.SaveProvider save:
                    _providersAfter[save.Id] = new ProviderState(save.Id, save.Provider.Kind, save.Provider.Enabled, UsesSecret(save.Provider), 0);
                    break;
                case IdentityChange.DeleteProvider delete:
                    _providersAfter.Remove(delete.Id);
                    break;
            }
        }

        _logins = _after.Values.ToLookup(u => u.LoginNorm, StringComparer.Ordinal);
    }

    /// <summary>Checks a set of changes.</summary>
    /// <param name="changes">The changes; users as <see cref="Normalize"/> returns them.</param>
    /// <param name="users">Every account, deleted ones included.</param>
    /// <param name="providers">Every provider.</param>
    /// <param name="actor">The publishing user, or <see langword="null"/> for the system.</param>
    /// <param name="now">The time.</param>
    /// <param name="versions">Whether the expected versions must be the current ones (at the publish; a draft only gets a warning from CFG).</param>
    /// <returns>The findings, in the order of the changes, then those of the whole.</returns>
    public static IReadOnlyList<IdentityFinding> Check(IReadOnlyList<IdentityChange> changes, IReadOnlyDictionary<UserId, AccountState> users,
        IReadOnlyDictionary<Guid, ProviderState> providers, UserId? actor, DateTimeOffset now, bool versions)
    {
        var rules = new IdentityRules(changes, users, providers, actor, now);
        foreach (var change in changes)
        {
            rules.Check(change, versions);
        }

        rules.CheckAdministrators();
        return rules._findings;
    }

    /// <summary>The account as it is stored: trimmed, without empty texts, UTC to the millisecond, and no authentication for templates and scripts (U2).</summary>
    /// <param name="user">The account.</param>
    /// <returns>The account to store.</returns>
    public static NewUser Normalize(NewUser user) => user with
    {
        Login = user.Login.Trim(),
        DisplayName = user.DisplayName.Trim(),
        Email = Text(user.Email),
        Phone = Text(user.Phone),
        Language = Text(user.Language) ?? "en",
        TimeZone = Text(user.TimeZone),
        AuthSource = user.Kind is UserKind.Template or UserKind.Script ? AuthSource.None : user.AuthSource,
        ExternalId = Text(user.ExternalId),
        ExternalProvider = Guid.TryParse(user.ExternalProvider, out var provider) ? provider.ToString() : Text(user.ExternalProvider),
        ValidFrom = UserDocumentVersion.Stored(user.ValidFrom),
        ValidUntil = UserDocumentVersion.Stored(user.ValidUntil),
        AllowedClients = user.AllowedClients ?? new HashSet<ClientKind>(),
        AllowedWorkstations = [.. (user.AllowedWorkstations ?? []).Select(w => w.Trim()).Where(w => w.Length > 0).Distinct(StringComparer.Ordinal)],
        SessionPolicy = user.SessionPolicy ?? SessionPolicy.Default,
        MustChangePassword = false,
    };

    /// <summary>Whether the provider signs in with a secret: an LDAP service account or a confidential OIDC client.</summary>
    /// <param name="provider">The provider.</param>
    /// <returns><see langword="true"/> when it needs one.</returns>
    public static bool UsesSecret(IdentityProviderDraft provider) => provider.Kind == IdentityProviderKind.Ldap || provider.Oidc?.ConfidentialClient == true;

    /// <summary>Whether a save brings a deleted account back.</summary>
    private static bool Restores(AccountState? before) => before is { DeletedAt: not null };

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsBreakGlass(IdentityChange.SaveUser save) => save.User.Kind == UserKind.BreakGlass
        || string.Equals(save.User.Login, UserDirectory.BreakGlassLogin, StringComparison.OrdinalIgnoreCase);

    private AccountState After(IdentityChange.SaveUser save)
    {
        var u = save.User;
        var keepsPassword = u.AuthSource == AuthSource.Local && _before.GetValueOrDefault(save.Id) is { DeletedAt: null, AuthSource: AuthSource.Local, HasPassword: true };
        return new AccountState(save.Id, u.Login, u.Kind, u.Enabled, u.Administrator, u.AuthSource, u.ExternalId, u.ExternalProvider, u.ValidFrom, u.ValidUntil, keepsPassword, null, 0);
    }

    private void Check(IdentityChange change, bool versions)
    {
        switch (change)
        {
            case IdentityChange.SaveUser save:
                CheckSave(save, versions);
                break;
            case IdentityChange.DeleteUser delete:
                CheckDelete(delete, versions);
                break;
            case IdentityChange.SaveProvider save:
                CheckProvider(save, versions);
                break;
            case IdentityChange.DeleteProvider delete:
                if (Exists(delete, _providersBefore.GetValueOrDefault(delete.Id)?.Version, delete.ExpectedVersion, IdentityErrors.ProviderNotFound(delete.Id), versions))
                {
                    RequireAdministrator(delete);
                    WarnAffected(delete, delete.Id);
                }

                break;
        }
    }

    private void CheckSave(IdentityChange.SaveUser save, bool versions)
    {
        var before = _before.GetValueOrDefault(save.Id);
        var live = before is { DeletedAt: null } ? before : null;
        if (live?.Kind == UserKind.BreakGlass || live is null && IsBreakGlass(save))
        {
            // The emergency account is created, enabled and given its password outside any draft, each act on its own (spec IDN §11).
            Add(save, null, BreakGlass());
            return;
        }

        if (save.ExpectedVersion is null ? live is not null : !Exists(save, live?.Version, save.ExpectedVersion, IdentityErrors.UserNotFound(save.Id), versions))
        {
            if (save.ExpectedVersion is null)
            {
                Add(save, null, IdentityErrors.VersionConflict());
            }

            return;
        }

        CheckFields(save, live);
        CheckPrivileges(save, before, live);
        if (save.User is { AuthSource: AuthSource.Local, Kind: not (UserKind.Template or UserKind.Script) } && !_after[save.Id].HasPassword)
        {
            Warn(save, null, Error.Create(ErrorKind.Unprocessable, "identity.user.no_password", ("login", save.User.Login)));
        }
    }

    // U1, U2 and the values.
    private void CheckFields(IdentityChange.SaveUser save, AccountState? live)
    {
        var user = save.User;
        if (live is not null && !string.Equals(live.Login, user.Login, StringComparison.Ordinal))
        {
            // The login names the person in the history and in the directory: it never changes.
            Field(save, "/login", CommonErrorCodes.ValueNotAllowed);
        }
        else if (live is null && (user.Login.Length is < 2 or > 64 || !LoginRegex().IsMatch(user.Login)))
        {
            Add(save, "/login", Error.Create(ErrorKind.Validation, "identity.user.login_invalid"));
        }
        else if (live is null && _logins[user.Login.ToLowerInvariant()].Any(o => o.Id != save.Id && (o.DeletedAt is null || o.DeletedAt > _now - _loginReuse)))
        {
            Add(save, "/login", IdentityErrors.LoginTaken(user.Login));
        }

        if (live is not null && user.Kind == UserKind.BreakGlass)
        {
            Field(save, "/kind", CommonErrorCodes.ValueNotAllowed);
        }

        Length(save, "/displayName", user.DisplayName, 128);
        if (user.DisplayName.Length == 0)
        {
            Field(save, "/displayName", CommonErrorCodes.ValueRequired);
        }

        Length(save, "/email", user.Email, 256);
        Length(save, "/phone", user.Phone, 64);
        Length(save, "/language", user.Language, 35);
        if (user.TimeZone is { } zone && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
        {
            Field(save, "/timeZone", CommonErrorCodes.ValueNotAllowed);
        }

        if (user.ValidFrom is { } from && user.ValidUntil is { } until && until <= from)
        {
            Field(save, "/validUntil", CommonErrorCodes.ValueOutOfRange);
        }

        var policy = user.SessionPolicy!;
        Minimum(save, "/sessionPolicy/maxConcurrentSessions", policy.MaxConcurrentSessions, 0);
        Minimum(save, "/sessionPolicy/idleLockMinutes", policy.IdleLock.TotalMinutes, 1);
        Minimum(save, "/sessionPolicy/maxSessionLengthMinutes", policy.MaxSessionLength.TotalMinutes, 1);

        var state = _after[save.Id];
        if (state.External && (live is null || live.AuthSource != state.AuthSource || live.ExternalProvider != state.ExternalProvider))
        {
            if (state.ExternalProvider is null)
            {
                Field(save, "/externalProvider", CommonErrorCodes.ValueRequired);
            }
            else if (!HasProvider(state, enabledOnly: false))
            {
                Add(save, "/externalProvider", Error.Create(ErrorKind.NotFound, "identity.provider.not_found", ("id", state.ExternalProvider)));
            }
        }
    }

    // U4, U5, U8, U9.
    private void CheckPrivileges(IdentityChange.SaveUser save, AccountState? before, AccountState? live)
    {
        var user = save.User;
        if (live is null)
        {
            // Bringing an account back also brings back the rights still stored for its id.
            if (user.Administrator || Restores(before))
            {
                RequireAdministrator(save);
            }

            return;
        }

        var self = _actor == save.Id;
        var (from, to) = (live.Privileges, _after[save.Id].Privileges);
        if (PrivilegeRules.ChangesOwnStanding(from, to, self))
        {
            Add(save, null, IdentityErrors.SelfChangeForbidden());
        }

        if (PrivilegeRules.ChangeNeedsAdministrator(from, to, self))
        {
            RequireAdministrator(save);
        }
    }

    private void CheckDelete(IdentityChange.DeleteUser delete, bool versions)
    {
        var live = _before.GetValueOrDefault(delete.Id) is { DeletedAt: null } found ? found : null;
        if (live?.Kind == UserKind.BreakGlass)
        {
            Add(delete, null, BreakGlass());
        }
        else if (Exists(delete, live?.Version, delete.ExpectedVersion, IdentityErrors.UserNotFound(delete.Id), versions) && PrivilegeRules.IsProtected(live!.Privileges))
        {
            RequireAdministrator(delete);
        }
    }

    private void CheckProvider(IdentityChange.SaveProvider save, bool versions)
    {
        var live = _providersBefore.GetValueOrDefault(save.Id);
        if (save.ExpectedVersion is null && live is not null)
        {
            Add(save, null, IdentityErrors.VersionConflict());
            return;
        }

        if (save.ExpectedVersion is not null && !Exists(save, live?.Version, save.ExpectedVersion, IdentityErrors.ProviderNotFound(save.Id), versions))
        {
            return;
        }

        RequireAdministrator(save);
        if (live is not null && live.Kind != save.Provider.Kind)
        {
            Field(save, "/kind", CommonErrorCodes.ValueNotAllowed);
        }

        var hasSecret = save.NewSecret || UsesSecret(save.Provider) && live?.HasSecret == true;
        foreach (var field in IdentityProviderStore.Validate(save.Provider, hasSecret, id => _after.GetValueOrDefault(id) is { DeletedAt: null, Kind: UserKind.Template }))
        {
            Add(save, field.Path, new Error { Kind = ErrorKind.Validation, Code = field.Code, Args = field.Args });
        }

        if (live is { Enabled: true } && !save.Provider.Enabled)
        {
            WarnAffected(save, save.Id);
        }
    }

    /// <summary>U3 on the whole: an administrator stays, and one who can sign in stays when there is one now.</summary>
    private void CheckAdministrators()
    {
        var plain = _before.Values.Any(IsAdministrator) && !_after.Values.Any(IsAdministrator);
        var able = _before.Values.Any(u => CanSignIn(u, _providersBefore)) && !_after.Values.Any(u => CanSignIn(u, _providersAfter));
        if (plain || able)
        {
            _findings.Add(new IdentityFinding(null, null, IdentityErrors.LastAdministrator()));
        }
    }

    private static bool IsAdministrator(AccountState u) => u is { Kind: UserKind.Person, Administrator: true, Enabled: true, DeletedAt: null };

    private bool CanSignIn(AccountState u, IReadOnlyDictionary<Guid, ProviderState> providers) =>
        IsAdministrator(u) && !(u.ValidFrom > _now) && !(u.ValidUntil < _now) && (u.AuthSource == AuthSource.Local ? u.HasPassword : HasProvider(u, enabledOnly: true, providers));

    private bool HasProvider(AccountState u, bool enabledOnly, IReadOnlyDictionary<Guid, ProviderState>? providers = null) =>
        u.External && Guid.TryParse(u.ExternalProvider, out var id) && (providers ?? _providersAfter).TryGetValue(id, out var provider) && (provider.Enabled || !enabledOnly)
        && provider.Kind == (u.AuthSource == AuthSource.Directory ? IdentityProviderKind.Ldap : IdentityProviderKind.Oidc);

    private void WarnAffected(IdentityChange change, Guid provider)
    {
        var count = _after.Values.Count(u => u is { Enabled: true, DeletedAt: null } && u.UsesProvider(provider));
        if (count > 0)
        {
            Warn(change, null, Error.Create(ErrorKind.Unprocessable, "identity.provider.users_affected", ("count", count)));
        }
    }

    private void RequireAdministrator(IdentityChange change)
    {
        if (!_administrator)
        {
            Add(change, null, IdentityErrors.AdminRequired());
        }
    }

    private bool Exists(IdentityChange change, long? live, long? expected, Error missing, bool versions)
    {
        var error = live is null ? missing : versions && expected != live ? IdentityErrors.VersionConflict() : null;
        if (error is not null)
        {
            Add(change, null, error);
        }

        return error is null;
    }

    private void Length(IdentityChange change, string path, string? value, int max)
    {
        if (value?.Length > max)
        {
            Field(change, path, CommonErrorCodes.ValueTooLong, ("max", max));
        }
    }

    private void Minimum(IdentityChange change, string path, double value, int min)
    {
        if (value < min)
        {
            Field(change, path, CommonErrorCodes.ValueOutOfRange, ("min", min));
        }
    }

    private void Field(IdentityChange change, string path, ErrorCode code, params (string Key, object? Value)[] args) => Add(change, path, Error.Create(ErrorKind.Validation, code.Value, args));

    private void Add(IdentityChange change, string? path, Error error) => _findings.Add(new IdentityFinding(change, path, error));

    private void Warn(IdentityChange change, string? path, Error error) => _findings.Add(new IdentityFinding(change, path, error, Warning: true));

    private static Error BreakGlass() => Error.Create(ErrorKind.Unprocessable, "identity.breakglass.invalid");

    [GeneratedRegex(@"^[A-Za-z0-9._@-]+\z")]
    private static partial Regex LoginRegex();
}
