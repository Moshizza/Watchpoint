using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Configuration;
using Watchpoint.Identity.Internal.Lockout;
using Watchpoint.Identity.Internal.Passwords;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Internal;

/// <summary>Implementation of <see cref="IUserDirectory"/> managing users and enforcing rules U1–U7 (spec IDN §4).</summary>
internal sealed partial class UserDirectory : IUserDirectory, IUserNames
{
    private readonly IDbContextFactory<IdentityDbContext> _dbFactory;
    private readonly ISessionRegistry _sessionRegistry;
    private readonly IPasswordPolicy _passwordPolicy;
    private readonly Argon2PasswordHasher _passwordHasher;
    private readonly TimeProvider _clock;
    private readonly LockoutService? _lockout;
    private readonly int _historyCount;

    public event EventHandler<UserChangedEventArgs>? Changed;

    /// <summary>The only login of the break-glass account (spec IDN §11).</summary>
    internal const string BreakGlassLogin = "breakglass";
    private readonly Audit.IdentityAuditor _auditor;
    private readonly ILogger<UserDirectory>? _logger;
    private readonly UserCache _cache;
    private readonly UserWriteGate _gate;

    public UserDirectory(
        IDbContextFactory<IdentityDbContext> dbFactory,
        ISessionRegistry sessionRegistry,
        IPasswordPolicy passwordPolicy,
        Argon2PasswordHasher passwordHasher,
        TimeProvider clock,
        LockoutService? lockout = null,
        PasswordPolicyOptions? policyOptions = null,
        Audit.IdentityAuditor? auditor = null,
        ILogger<UserDirectory>? logger = null,
        UserCache? cache = null,
        UserWriteGate? gate = null)
    {
        _gate = gate ?? new UserWriteGate();
        _auditor = auditor ?? new Audit.IdentityAuditor(clock ?? throw new ArgumentNullException(nameof(clock)));
        _logger = logger;
        _lockout = lockout;
        _historyCount = (policyOptions ?? new PasswordPolicyOptions()).HistoryCount;
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _cache = cache ?? new UserCache(dbFactory);
        _sessionRegistry = sessionRegistry ?? throw new ArgumentNullException(nameof(sessionRegistry));
        _passwordPolicy = passwordPolicy ?? throw new ArgumentNullException(nameof(passwordPolicy));
        _passwordHasher = passwordHasher ?? throw new ArgumentNullException(nameof(passwordHasher));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Result<User> Get(UserId id)
    {
        // From memory only (#272, #369): never a synchronous connection open.
        if (_cache.Loaded.ById.TryGetValue(id, out var cached))
        {
            return cached.User;
        }

        _cache.RequestRefresh();
        return IdentityErrors.UserNotFound(id);
    }

    /// <inheritdoc />
    public string? NameOf(UserId? id) =>
        id is { } user && _cache.Current is { } users && users.ById.TryGetValue(user, out var cached) ? cached.User.DisplayName : null;

    public Result<User> FindByLogin(string login)
    {
        if (string.IsNullOrWhiteSpace(login))
        {
            return Error.NotFound("identity.user.not_found", ("login", login ?? ""));
        }

        var snapshot = _cache.Loaded;
        if (snapshot.ByLogin.TryGetValue(login.Trim().ToLowerInvariant(), out var id) && snapshot.ById.TryGetValue(id, out var cached))
        {
            return cached.User;
        }

        _cache.RequestRefresh();
        return Error.NotFound("identity.user.not_found", ("login", login));
    }

    public Page<User> Query(UserQuery query, PageRequest page)
    {
        var limit = page.Limit <= 0 ? 100 : Math.Min(page.Limit, 1000);
        return new Page<User>(QueryCache(_cache.Loaded, query, limit), null);
    }

    public async Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct)
    {
        try
        {
            return await CreateCoreAsync(user, initialPassword, ctx, ct).ConfigureAwait(false);
        }
        catch (HashPoolBusyException)
        {
            return IdentityErrors.RateLimited();
        }
    }

    private async Task<Result<UserId>> CreateCoreAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(ctx);

        // U1: Login 2–64 chars, ^[A-Za-z0-9._@-]+$, unique case-insensitively
        var login = user.Login?.Trim() ?? string.Empty;
        if (login.Length < 2 || login.Length > 64 || !LoginRegex().IsMatch(login))
        {
            return Error.Validation("identity.user.login_invalid", [FieldError.Create("/login", ErrorCode.FromTrusted("identity.user.login_invalid"))]);
        }

        var loginNorm = login.ToLowerInvariant();
        var now = _clock.GetUtcNow();

        using var lease = await _gate.EnterAsync(ct).ConfigureAwait(false);
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Check login uniqueness (U1 / U7: reusable after 30 days if soft deleted)
        // Every row with this login counts, not the first one found: an old deleted row must not hide an active one.
        var reuseLimit = now - TimeSpan.FromDays(30);
        // (Dates are compared in memory: the SQLite provider of the unit tests cannot compare DateTimeOffset.)
        var deletions = await db.Users
            .Where(u => u.LoginNorm == loginNorm)
            .Select(u => u.DeletedAt)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (deletions.Any(deletedAt => deletedAt is null || deletedAt > reuseLimit))
        {
            return IdentityErrors.LoginTaken(login);
        }

        // U2: Template, Script and Federation users cannot sign in and have AuthSource.None
        var effectiveKind = user.Kind;
        var effectiveAuthSource = user.AuthSource;
        if (!effectiveKind.SignsIn())
        {
            effectiveAuthSource = AuthSource.None;
        }

        // Break-glass (spec IDN §11): one account, login `breakglass`, local password, administrator, no password change
        // flow and no MFA (it must work when everything else fails). Its creation is a critical, audited act.
        var isBreakGlass = effectiveKind == UserKind.BreakGlass;
        var effectiveAdministrator = user.Administrator;
        var effectiveMustChange = user.MustChangePassword;
        var effectiveMfa = user.Mfa;
        if (isBreakGlass || loginNorm == BreakGlassLogin)
        {
            if (!isBreakGlass)
            {
                return IdentityErrors.BreakGlassInvalid("/kind");
            }

            if (loginNorm != BreakGlassLogin)
            {
                return IdentityErrors.BreakGlassInvalid("/login");
            }

            if (effectiveAuthSource != AuthSource.Local)
            {
                return IdentityErrors.BreakGlassInvalid("/authSource");
            }

            if (await db.Users.AnyAsync(u => u.Kind == nameof(UserKind.BreakGlass) && u.DeletedAt == null, ct).ConfigureAwait(false))
            {
                return IdentityErrors.BreakGlassExists();
            }

            effectiveAdministrator = true;
            effectiveMustChange = false;
            effectiveMfa = MfaPolicy.NotRequired;
        }

        if (PrivilegeRules.IsUnattendedAdministrator(effectiveKind, effectiveAdministrator))
        {
            return IdentityErrors.ScriptAdministrator();
        }

        // U5: Only administrators can create administrators
        if (effectiveAdministrator)
        {
            if (ctx.Actor is { } actorId)
            {
                var actor = await db.Users.FindAsync([actorId], ct).ConfigureAwait(false);
                if (actor is null || !PrivilegeRules.ActsAsAdministrator(actor.Administrator, actor.Enabled, actor.DeletedAt))
                {
                    return IdentityErrors.AdminRequired();
                }
            }
        }

        // Directory and OIDC accounts have no local password (spec IDN §8): their provider checks it.
        if (effectiveAuthSource is AuthSource.Directory or AuthSource.Oidc && initialPassword is not null)
        {
            return IdentityErrors.ExternalAccount();
        }

        string? passwordHash = null;
        if (effectiveAuthSource == AuthSource.Local)
        {
            if (string.IsNullOrEmpty(initialPassword))
            {
                return Error.Validation("common.validation.failed", [FieldError.Create("/password", ErrorCode.FromTrusted("common.value.required"))]);
            }

            var policyResult = await _passwordPolicy.ValidateAsync(initialPassword, login, user.DisplayName, null, ct).ConfigureAwait(false);
            if (!policyResult.IsSuccess)
            {
                return policyResult.Error;
            }

            passwordHash = await _passwordHasher.HashPasswordAsync(initialPassword, ct).ConfigureAwait(false);
        }

        var id = UserId.New();
        var entity = new UserEntity
        {
            Id = id,
            Login = login,
            LoginNorm = loginNorm,
            DisplayName = user.DisplayName,
            Email = user.Email,
            Phone = user.Phone,
            Language = string.IsNullOrWhiteSpace(user.Language) ? "en" : user.Language,
            TimeZone = user.TimeZone,
            Kind = effectiveKind.ToString(),
            Enabled = user.Enabled,
            Administrator = effectiveAdministrator,
            AuthSource = effectiveAuthSource.ToString(),
            ExternalId = user.ExternalId,
            ExternalProvider = user.ExternalProvider,
            ValidFrom = user.ValidFrom,
            ValidUntil = user.ValidUntil,
            AllowedClientsJson = JsonSerializer.Serialize(user.AllowedClients?.Select(c => c.ToString()) ?? []),
            AllowedWorkstationsJson = JsonSerializer.Serialize(user.AllowedWorkstations ?? []),
            SessionPolicyJson = JsonSerializer.Serialize(user.SessionPolicy ?? SessionPolicy.Default),
            MfaPolicy = effectiveMfa.ToString(),
            PasswordHash = passwordHash,
            PasswordChangedAt = passwordHash is not null ? now : null,
            MustChangePassword = effectiveMustChange,
            LastSignInAt = null,
            Notes = user.Notes,
            DeletedAt = null,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.Users.Add(entity);

        if (passwordHash is not null)
        {
            db.PasswordHistory.Add(new PasswordHistoryEntity
            {
                Id = Guid.NewGuid(),
                UserId = id,
                Hash = passwordHash,
                CreatedAt = now,
            });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        _cache.Put(entity);
        if (isBreakGlass)
        {
            await AuditBreakGlassAccountAsync("created", id, ctx, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await _auditor.RecordAsync("identity.userCreated", IdentityAuditOutcome.Success, ctx.Actor, id, IdentityAuditSeverity.Sensitive, CancellationToken.None, ctx.Comment,
                ("origin", ctx.Origin), ("kind", entity.Kind), ("administrator", Flag(entity.Administrator)), ("enabled", Flag(entity.Enabled))).ConfigureAwait(false);
        }

        Changed?.Invoke(this, new UserChangedEventArgs(id, "Created"));

        return id;
    }

    // Nothing about the break-glass account changes silently: log 2731 and a critical audit record.
    private async Task AuditBreakGlassAccountAsync(string action, UserId id, ChangeContext ctx, CancellationToken ct)
    {
        if (_logger is not null)
        {
            IdentityLog.BreakGlassAccountChanged(_logger, action, id.ToString(), ctx.Actor?.ToString() ?? "system");
        }

        await _auditor.RecordAsync("identity.breakGlassAccountChanged", IdentityAuditOutcome.Success, ctx.Actor, id, IdentityAuditSeverity.Critical, ct, ctx.Comment,
            ("action", action), ("origin", ctx.Origin)).ConfigureAwait(false);
    }

    /// <summary>Which fields of an account were changed. The values are personal: only those that say what the account may do are named.</summary>
    private async Task AuditUpdateAsync(UserEntity entity, HashSet<string> changed, ChangeContext ctx)
    {
        // The password goes with the kind of account; the other names end as they are stored.
        string[] fields = [.. changed.Where(f => f != nameof(entity.PasswordHash))
            .Select(f => JsonNamingPolicy.CamelCase.ConvertName(f.EndsWith("Json", StringComparison.Ordinal) ? f[..^4] : f)).Order(StringComparer.Ordinal)];
        if (fields.Length == 0)
        {
            return;
        }

        List<(string, string?)> details = [("origin", ctx.Origin), ("fields", string.Join(',', fields))];
        var standing = false;
        foreach (var (field, value) in new[]
        {
            (nameof(entity.Enabled), Flag(entity.Enabled)), (nameof(entity.Administrator), Flag(entity.Administrator)), (nameof(entity.Kind), entity.Kind), (nameof(entity.AuthSource), entity.AuthSource),
        })
        {
            if (changed.Contains(field))
            {
                details.Add((JsonNamingPolicy.CamelCase.ConvertName(field), value));
                standing = true;
            }
        }

        await _auditor.RecordAsync("identity.userUpdated", IdentityAuditOutcome.Success, ctx.Actor, entity.Id, standing ? IdentityAuditSeverity.Sensitive : IdentityAuditSeverity.Normal,
            CancellationToken.None, ctx.Comment, [.. details]).ConfigureAwait(false);
    }

    private static string Flag(bool value) => value ? "true" : "false";

    public async Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(ctx);

        using var lease = await _gate.EnterAsync(ct).ConfigureAwait(false);
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        // Storage queries do not track by default: this entity is edited and saved below.
        var entity = await db.Users.AsTracking().FirstOrDefaultAsync(u => u.Id == id, ct).ConfigureAwait(false);
        if (entity is null || entity.DeletedAt is not null)
        {
            return IdentityErrors.UserNotFound(id);
        }

        if (entity.RowVersion != expectedVersion)
        {
            return IdentityErrors.VersionConflict();
        }

        // U4, then U5, U8 and U9 (PrivilegeRules).
        var before = Privileges.Of(MapToUser(entity));
        var after = new Privileges(update.Administrator ?? before.Administrator, update.Enabled ?? before.Enabled, update.Kind ?? before.Kind, update.AuthSource ?? before.AuthSource,
            update.ExternalId ?? before.ExternalId, update.ExternalProvider ?? before.ExternalProvider);
        var self = ctx.Actor == id;
        if (PrivilegeRules.ChangesOwnStanding(before, after, self))
        {
            return IdentityErrors.SelfChangeForbidden();
        }

        if (PrivilegeRules.ChangeNeedsAdministrator(before, after, self) && !await ActorIsAdministratorAsync(db, id, "identity.userUpdated", ctx, ct).ConfigureAwait(false))
        {
            return IdentityErrors.AdminRequired();
        }

        if (PrivilegeRules.IsUnattendedAdministrator(after.Kind, after.Administrator))
        {
            return IdentityErrors.ScriptAdministrator();
        }

        // Break-glass (spec IDN §11): the account keeps its kind, administrator flag, local authentication and MFA
        // exemption; no other account becomes break-glass by update.
        var isBreakGlass = entity.Kind == nameof(UserKind.BreakGlass);
        if (update.Kind == UserKind.BreakGlass && !isBreakGlass)
        {
            return IdentityErrors.BreakGlassInvalid("/kind");
        }

        if (isBreakGlass)
        {
            if (update.Kind is { } newKind && newKind != UserKind.BreakGlass)
            {
                return IdentityErrors.BreakGlassInvalid("/kind");
            }

            if (update.Administrator is false)
            {
                return IdentityErrors.BreakGlassInvalid("/administrator");
            }

            if (update.AuthSource is { } newSource && newSource != AuthSource.Local)
            {
                return IdentityErrors.BreakGlassInvalid("/authSource");
            }

            if (update.Mfa is { } newMfa && newMfa != MfaPolicy.NotRequired)
            {
                return IdentityErrors.BreakGlassInvalid("/mfa");
            }
        }

        // U3: an active administrator who can sign in must stay.
        var now = _clock.GetUtcNow();
        var clear = update.Clear;
        if (entity.Administrator)
        {
            var account = AccountState.Of(entity);
            var next = account with
            {
                Administrator = after.Administrator,
                Enabled = after.Enabled,
                Kind = after.Kind,
                AuthSource = after.AuthSource,
                ExternalId = after.ExternalId,
                ExternalProvider = after.ExternalProvider,
                HasPassword = after.AuthSource == AuthSource.Local && account.HasPassword,
                ValidFrom = clear.HasFlag(UserClearFields.ValidFrom) ? null : update.ValidFrom ?? entity.ValidFrom,
                ValidUntil = clear.HasFlag(UserClearFields.ValidUntil) ? null : update.ValidUntil ?? entity.ValidUntil,
            };
            if (await LocksOutAsync(db, next, ct).ConfigureAwait(false))
            {
                return IdentityErrors.LastAdministrator();
            }
        }

        // Apply updates
        var wasEnabled = entity.Enabled;
        if (update.DisplayName is not null) entity.DisplayName = update.DisplayName;
        if (update.Email is not null) entity.Email = update.Email;
        if (update.Phone is not null) entity.Phone = update.Phone;
        if (update.Language is not null) entity.Language = update.Language;
        if (update.TimeZone is not null) entity.TimeZone = update.TimeZone;
        if (update.Kind is { } k) entity.Kind = k.ToString();
        if (update.Enabled is { } en) entity.Enabled = en;
        if (update.Administrator is { } adm) entity.Administrator = adm;
        if (update.AuthSource is { } src)
        {
            entity.AuthSource = src.ToString();
            if (src != AuthSource.Local)
            {
                // A local password left on an external account could never be used and must not linger (spec IDN §8).
                entity.PasswordHash = null;
                entity.MustChangePassword = false;
            }
        }

        if (update.ExternalId is not null) entity.ExternalId = update.ExternalId;
        if (update.ExternalProvider is not null) entity.ExternalProvider = update.ExternalProvider;
        if (update.ValidFrom is not null) entity.ValidFrom = update.ValidFrom;
        if (update.ValidUntil is not null) entity.ValidUntil = update.ValidUntil;
        if (update.AllowedClients is not null) entity.AllowedClientsJson = JsonSerializer.Serialize(update.AllowedClients.Select(c => c.ToString()));
        if (update.AllowedWorkstations is not null) entity.AllowedWorkstationsJson = JsonSerializer.Serialize(update.AllowedWorkstations);
        if (update.SessionPolicy is not null) entity.SessionPolicyJson = JsonSerializer.Serialize(update.SessionPolicy);
        if (update.Mfa is { } mfa) entity.MfaPolicy = mfa.ToString();
        if (update.Notes is not null) entity.Notes = update.Notes;
        if (clear.HasFlag(UserClearFields.Email)) entity.Email = null;
        if (clear.HasFlag(UserClearFields.Phone)) entity.Phone = null;
        if (clear.HasFlag(UserClearFields.TimeZone)) entity.TimeZone = null;
        if (clear.HasFlag(UserClearFields.ValidFrom)) entity.ValidFrom = null;
        if (clear.HasFlag(UserClearFields.ValidUntil)) entity.ValidUntil = null;

        var breakGlassEnabled = isBreakGlass && update.Enabled is true && !wasEnabled;
        HashSet<string> changed = [.. db.Entry(entity).Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name)];
        entity.RowVersion++;
        entity.UpdatedAt = now;

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        _cache.Put(entity);

        if (breakGlassEnabled)
        {
            await AuditBreakGlassAccountAsync("enabled", id, ctx, CancellationToken.None).ConfigureAwait(false);
            changed.Remove(nameof(entity.Enabled));
        }

        await AuditUpdateAsync(entity, changed, ctx).ConfigureAwait(false);

        // Automatic revocation if disabled or admin flag removed (spec IDN §6.3)
        // ... or the kind became one that cannot sign in (U2)
        if (update.Enabled is false || (update.Administrator is false && entity.Administrator == false) ||
            update.Kind?.SignsIn() == false)
        {
            await _sessionRegistry.RevokeAllAsync(id, "User disabled or privileges changed", ctx.Actor, ct).ConfigureAwait(false);
        }

        Changed?.Invoke(this, new UserChangedEventArgs(id, "Updated"));
        return Result.Success();
    }

    public async Task<Result> DeleteAsync(UserId id, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        using var lease = await _gate.EnterAsync(ct).ConfigureAwait(false);
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var entity = await db.Users.AsTracking().FirstOrDefaultAsync(u => u.Id == id, ct).ConfigureAwait(false);
        if (entity is null || entity.DeletedAt is not null)
        {
            return IdentityErrors.UserNotFound(id);
        }

        // U8
        if (PrivilegeRules.IsProtected(Privileges.Of(MapToUser(entity))) && !await ActorIsAdministratorAsync(db, id, "identity.userDeleted", ctx, ct).ConfigureAwait(false))
        {
            return IdentityErrors.AdminRequired();
        }

        // U3
        var now = _clock.GetUtcNow();
        if (entity.Administrator && await LocksOutAsync(db, AccountState.Of(entity) with { DeletedAt = now }, ct).ConfigureAwait(false))
        {
            return IdentityErrors.LastAdministrator();
        }

        entity.DeletedAt = now;
        entity.UpdatedAt = now;
        entity.RowVersion++;

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        _cache.Put(entity);

        await _auditor.RecordAsync("identity.userDeleted", IdentityAuditOutcome.Success, ctx.Actor, id, IdentityAuditSeverity.Sensitive, CancellationToken.None, ctx.Comment,
            ("origin", ctx.Origin)).ConfigureAwait(false);

        // U7: Deleting a user revokes all sessions
        await _sessionRegistry.RevokeAllAsync(id, "User deleted", ctx.Actor, ct).ConfigureAwait(false);

        Changed?.Invoke(this, new UserChangedEventArgs(id, "Deleted"));
        return Result.Success();
    }

    public async Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct)
    {
        try
        {
            return await SetPasswordCoreAsync(id, newPassword, mustChange, ctx, ct).ConfigureAwait(false);
        }
        catch (HashPoolBusyException)
        {
            return IdentityErrors.RateLimited();
        }
    }

    private async Task<Result> SetPasswordCoreAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        using var lease = await _gate.EnterAsync(ct).ConfigureAwait(false);
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var entity = await db.Users.AsTracking().FirstOrDefaultAsync(u => u.Id == id, ct).ConfigureAwait(false);
        if (entity is null || entity.DeletedAt is not null)
        {
            return IdentityErrors.UserNotFound(id);
        }

        // U9 (covers U8): setting another user's password needs an administrator; a user setting their own password (the
        // change-token flow) is the self-service path, not an administration.
        if (ctx.Actor != id && !await ActorIsAdministratorAsync(db, id, "identity.passwordReset", ctx, ct).ConfigureAwait(false))
        {
            return IdentityErrors.AdminRequired();
        }

        if (entity.AuthSource is nameof(AuthSource.Directory) or nameof(AuthSource.Oidc))
        {
            return IdentityErrors.ExternalAccount();
        }

        var policyResult = await _passwordPolicy.ValidateAsync(newPassword, entity.Login, entity.DisplayName, id, ct).ConfigureAwait(false);
        if (!policyResult.IsSuccess)
        {
            return policyResult.Error;
        }

        var now = _clock.GetUtcNow();
        var newHash = await _passwordHasher.HashPasswordAsync(newPassword, ct).ConfigureAwait(false);

        entity.PasswordHash = newHash;
        entity.PasswordChangedAt = now;
        entity.MustChangePassword = mustChange;
        entity.UpdatedAt = now;
        entity.RowVersion++;

        await AddToHistoryAsync(db, id, newHash, now, ct).ConfigureAwait(false);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        _cache.Put(entity);

        // Written down before anything else that can fail: the password is changed.
        if (entity.Kind == nameof(UserKind.BreakGlass))
        {
            await AuditBreakGlassAccountAsync("passwordReset", id, ctx, CancellationToken.None).ConfigureAwait(false);
        }
        else if (ctx.Actor == id)
        {
            await AuditPasswordChangedAsync(id, forced: true).ConfigureAwait(false);
        }
        else
        {
            await _auditor.RecordAsync("identity.passwordReset", IdentityAuditOutcome.Success, ctx.Actor, id, IdentityAuditSeverity.Sensitive, CancellationToken.None, ctx.Comment,
                ("origin", ctx.Origin), ("mustChange", Flag(mustChange))).ConfigureAwait(false);
        }

        // Admin reset revokes all sessions of the user
        await _sessionRegistry.RevokeAllAsync(id, "Password reset by administrator", ctx.Actor, ct).ConfigureAwait(false);

        Changed?.Invoke(this, new UserChangedEventArgs(id, "PasswordReset"));
        return Result.Success();
    }

    /// <summary>Somebody chose a new password for themselves.</summary>
    private ValueTask AuditPasswordChangedAsync(UserId id, bool forced, SessionId? session = null) =>
        _auditor.RecordAsync("identity.passwordChanged", IdentityAuditOutcome.Success, id, id, IdentityAuditSeverity.Normal, CancellationToken.None, null,
            ("forced", Flag(forced)), ("sessionId", session?.ToString()));

    /// <summary>U3 (<see cref="AdministratorRule"/>) for the change of one administrator.</summary>
    private async Task<bool> LocksOutAsync(IdentityDbContext db, AccountState after, CancellationToken ct)
    {
        var (administrators, providers) = await AdministratorRule.LoadAsync(db, ct).ConfigureAwait(false);
        return AdministratorRule.LocksOut(administrators.Values, providers, administrators.Values.Where(a => a.Id != after.Id).Append(after), providers, _clock.GetUtcNow());
    }

    /// <summary>
    /// U5, U8 and U9 (spec IDN §4): the acting user must be an enabled administrator; a change without acting user is the
    /// system. A refusal is audited as Denied under <paramref name="action"/>.
    /// </summary>
    private async Task<bool> ActorIsAdministratorAsync(IdentityDbContext db, UserId target, string action, ChangeContext ctx, CancellationToken ct)
    {
        if (ctx.Actor is not { } actorId)
        {
            return true;
        }

        var actor = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == actorId, ct).ConfigureAwait(false);
        if (actor is not null && PrivilegeRules.ActsAsAdministrator(actor.Administrator, actor.Enabled, actor.DeletedAt))
        {
            return true;
        }

        await _auditor.RecordAsync(action, IdentityAuditOutcome.Denied, ctx.Actor, target, IdentityAuditSeverity.Sensitive, ct, ctx.Comment,
            ("origin", ctx.Origin), ("code", "identity.user.admin_required")).ConfigureAwait(false);
        return false;
    }

    public async Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct)
    {
        try
        {
            return await ChangeOwnPasswordCoreAsync(id, current, newPassword, currentSession, ct).ConfigureAwait(false);
        }
        catch (HashPoolBusyException)
        {
            return IdentityErrors.RateLimited();
        }
    }

    private async Task<Result> ChangeOwnPasswordCoreAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var entity = await db.Users.AsTracking().FirstOrDefaultAsync(u => u.Id == id, ct).ConfigureAwait(false);
        if (entity is null || entity.DeletedAt is not null)
        {
            return IdentityErrors.UserNotFound(id);
        }

        if (entity.AuthSource is nameof(AuthSource.Directory) or nameof(AuthSource.Oidc))
        {
            return IdentityErrors.ExternalAccount();
        }

        if (string.IsNullOrEmpty(entity.PasswordHash))
        {
            return IdentityErrors.PasswordIncorrect();
        }

        // A new password that can never be hashed (too long, invalid Unicode) is refused before any hashing (spec IDN §5);
        // the rest of the policy (history…) waits for the current password, so it tells nothing to a stolen token.
        if (!string.IsNullOrEmpty(newPassword) && !Argon2PasswordHasher.TryNormalize(newPassword, out var normalizedNew))
        {
            return normalizedNew.Length > Argon2PasswordHasher.MaxPasswordLength || newPassword.Length > Argon2PasswordHasher.MaxPasswordLength
                ? IdentityErrors.PasswordTooLong(Argon2PasswordHasher.MaxPasswordLength)
                : IdentityErrors.PasswordInvalidCharacters();
        }

        // The current password is guessed here as it is at sign-in (by whoever holds an access token), so it is
        // bound by the same lockout (spec IDN §6.4).
        if (_lockout is not null)
        {
            var (locked, until) = await _lockout.CheckLockoutAsync(id, ct).ConfigureAwait(false);
            if (locked)
            {
                return IdentityErrors.Locked(until ?? _clock.GetUtcNow());
            }
        }

        var (verified, _) = await _passwordHasher.VerifyPasswordAsync(current, entity.PasswordHash, ct).ConfigureAwait(false);
        if (!verified)
        {
            if (_lockout is not null)
            {
                await _lockout.RecordFailureAsync(id, ct).ConfigureAwait(false);
            }

            return IdentityErrors.PasswordIncorrect();
        }

        var policyResult = await _passwordPolicy.ValidateAsync(newPassword, entity.Login, entity.DisplayName, id, ct).ConfigureAwait(false);
        if (!policyResult.IsSuccess)
        {
            return policyResult.Error;
        }

        var now = _clock.GetUtcNow();
        var newHash = await _passwordHasher.HashPasswordAsync(newPassword, ct).ConfigureAwait(false);

        entity.PasswordHash = newHash;
        entity.PasswordChangedAt = now;
        entity.MustChangePassword = false;
        entity.UpdatedAt = now;
        entity.RowVersion++;

        await AddToHistoryAsync(db, id, newHash, now, ct).ConfigureAwait(false);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        _cache.Put(entity);
        await AuditPasswordChangedAsync(id, forced: false, currentSession).ConfigureAwait(false);

        if (_lockout is not null)
        {
            await _lockout.ResetFailuresAsync(id, ct).ConfigureAwait(false);
        }

        // Self password change revokes all other sessions of the user (spec IDN §6.3): whoever knew the old
        // password, or stole a refresh token, is out.
        await _sessionRegistry.RevokeWhereAsync(
            s => s.UserId == id && (currentSession is null || s.Id != currentSession.Value),
            "Password changed by user",
            ct).ConfigureAwait(false);

        Changed?.Invoke(this, new UserChangedEventArgs(id, "PasswordChanged"));
        return Result.Success();
    }

    // Keeps the last N hashes only (spec IDN §5, §7.3): an old hash that the policy no longer checks is only
    // something more to steal.
    private async Task AddToHistoryAsync(IdentityDbContext db, UserId id, string hash, DateTimeOffset now, CancellationToken ct)
    {
        var previous = await db.PasswordHistory.Where(h => h.UserId == id).ToListAsync(ct).ConfigureAwait(false);
        db.PasswordHistory.RemoveRange(previous.OrderByDescending(h => h.CreatedAt).Skip(Math.Max(_historyCount - 1, 0)));

        if (_historyCount > 0)
        {
            db.PasswordHistory.Add(new PasswordHistoryEntity
            {
                Id = Guid.NewGuid(),
                UserId = id,
                Hash = hash,
                CreatedAt = now,
            });
        }
    }

    /// <summary>Announces a user changed by another node (seen by the cache refresh).</summary>
    internal void RaiseChanged(UserChangedEventArgs change) => Changed?.Invoke(this, change);

    /// <summary>Records a user row written outside this class (e.g. the last sign-in time) in the cache.</summary>
    internal void Written(UserEntity entity) => _cache.Put(entity);

    /// <summary><see cref="Query"/> on the cache: the same filters and order as the database query.</summary>
    private static List<User> QueryCache(UserCache.Snapshot snapshot, UserQuery query, int limit)
    {
        var text = string.IsNullOrWhiteSpace(query.Text) ? null : query.Text.Trim();
        return [.. snapshot.ById.Values
            .Where(e => text is null || e.LoginNorm.Contains(text, StringComparison.OrdinalIgnoreCase) || e.User.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase))
            .Where(e => query.Kind is not { } kind || e.User.Kind == kind)
            .Where(e => query.Enabled is not { } enabled || e.User.Enabled == enabled)
            .Where(e => query.AuthSource is not { } source || e.User.AuthSource == source)
            .Where(e => query.Administrator is not { } admin || e.User.Administrator == admin)
            .OrderBy(e => e.LoginNorm, StringComparer.Ordinal)
            .Take(limit)
            .Select(e => e.User)];
    }

    internal static User MapToUser(UserEntity entity)
    {
        if (!Enum.TryParse<UserKind>(entity.Kind, out var kind))
        {
            kind = UserKind.Person;
        }

        if (!Enum.TryParse<AuthSource>(entity.AuthSource, out var authSource))
        {
            authSource = AuthSource.Local;
        }

        if (!Enum.TryParse<MfaPolicy>(entity.MfaPolicy, out var mfa))
        {
            mfa = MfaPolicy.Inherit;
        }

        var allowedClients = (JsonSerializer.Deserialize<List<string>>(entity.AllowedClientsJson) ?? [])
            .Select(s => Enum.TryParse<ClientKind>(s, out var c) ? (ClientKind?)c : null)
            .Where(c => c.HasValue)
            .Select(c => c!.Value)
            .ToHashSet();

        var allowedWorkstations = JsonSerializer.Deserialize<List<string>>(entity.AllowedWorkstationsJson) ?? [];
        var sessionPolicy = JsonSerializer.Deserialize<SessionPolicy>(entity.SessionPolicyJson) ?? SessionPolicy.Default;

        return new User(
            entity.Id,
            entity.Login,
            entity.DisplayName,
            entity.Email,
            entity.Phone,
            entity.Language,
            entity.TimeZone,
            kind,
            entity.Enabled,
            entity.Administrator,
            authSource,
            entity.ExternalId,
            entity.ExternalProvider,
            entity.ValidFrom,
            entity.ValidUntil,
            allowedClients,
            allowedWorkstations,
            sessionPolicy,
            mfa,
            entity.PasswordChangedAt,
            entity.MustChangePassword,
            entity.LastSignInAt,
            entity.Notes,
            entity.RowVersion);
    }

    [GeneratedRegex(@"^[A-Za-z0-9._@-]+$")]
    private static partial Regex LoginRegex();
}
