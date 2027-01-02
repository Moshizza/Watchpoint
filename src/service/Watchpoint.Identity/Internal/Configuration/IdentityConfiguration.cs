using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Audit;
using Watchpoint.Identity.Internal.Providers;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Internal.Configuration;

/// <summary>Users and providers as published configuration (spec IDN §4.1): the checks, and the writes in the publish transaction.</summary>
internal sealed class IdentityConfiguration(IDbContextFactory<IdentityDbContext> dbFactory, UserCache cache, UserDirectory directory, IdentityProviderStore providers, ISessionRegistry sessions,
    UserWriteGate gate, TimeProvider clock, IdentityAuditor auditor) : IIdentityConfiguration
{
    public async Task<IReadOnlyList<User>> ListUsersAsync(CancellationToken ct)
    {
        if (cache.Current is { } snapshot)
        {
            return [.. snapshot.ById.Values.Select(e => e.User).OrderBy(u => u.Id.Value)];
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Users.AsNoTracking().Where(u => u.DeletedAt == null).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(UserDirectory.MapToUser).OrderBy(u => u.Id.Value)];
    }

    public async Task<User?> FindUserAsync(UserId id, CancellationToken ct)
    {
        if (cache.Current is { } snapshot && snapshot.ById.TryGetValue(id, out var cached))
        {
            return cached.User;
        }

        // Not in memory: another node may just have created the user.
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id && u.DeletedAt == null, ct).ConfigureAwait(false) is { } row ? UserDirectory.MapToUser(row) : null;
    }

    public long VersionOf(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return UserDocumentVersion.Of(user);
    }

    public async Task<IReadOnlyList<IdentityFinding>> CheckAsync(IReadOnlyList<IdentityChange> changes, UserId? actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var normalized = changes.Select(Normalize).ToList();
        var findings = await CheckAsync(db, normalized, actor, versions: false, ct).ConfigureAwait(false);

        // The caller knows its own changes, not the normalized ones.
        return [.. findings.Select(f => f.Change is { } change ? f with { Change = changes[normalized.FindIndex(n => ReferenceEquals(n, change))] } : f)];
    }

    public async Task<Result<IPreparedIdentityBatch>> PrepareAsync(IReadOnlyList<IdentityChange> changes, ChangeContext context, Func<Guid, CancellationToken, Task<Result<string>>> readSecret,
        DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(readSecret);
        var batch = new Batch(this, context, await gate.EnterAsync(ct).ConfigureAwait(false));
        var kept = false;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            db.Database.SetDbConnection(connection, contextOwnsConnection: false);
            await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
            if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
            {
                // Other nodes wait with their writes too, reads go on: what is checked here is what is committed.
                await db.Database.ExecuteSqlRawAsync("LOCK TABLE wp_identity.users, wp_identity.identity_providers IN SHARE ROW EXCLUSIVE MODE", ct).ConfigureAwait(false);
            }

            var normalized = changes.Select(Normalize).ToList();
            if ((await CheckAsync(db, normalized, context.Actor, versions: true, ct).ConfigureAwait(false)).FirstOrDefault(f => !f.Warning) is { } broken)
            {
                await AuditDeniedAsync(broken, context, ct).ConfigureAwait(false);
                return broken.Path is { } path ? CommonErrors.ValidationFailed([new FieldError(path, broken.Error.Code, broken.Error.Args)]) : broken.Error;
            }

            foreach (var change in normalized)
            {
                var refused = change switch
                {
                    IdentityChange.SaveUser save => await SaveAsync(db, save, batch, ct).ConfigureAwait(false),
                    IdentityChange.DeleteUser delete => await DeleteAsync(db, delete, batch, ct).ConfigureAwait(false),
                    IdentityChange.SaveProvider save => await SaveAsync(db, save, readSecret, batch, ct).ConfigureAwait(false),
                    IdentityChange.DeleteProvider delete => await DeleteAsync(db, delete, batch, ct).ConfigureAwait(false),
                    _ => throw new InvalidOperationException($"Unknown change {change.GetType().Name}."),
                };
                if (refused is not null)
                {
                    return refused;
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            batch.Saved();
            kept = true;
            return batch;
        }
        finally
        {
            if (!kept)
            {
                await batch.AbortAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task ReloadAsync(IReadOnlyList<UserId> users, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(users);
        foreach (var change in await cache.RefreshAsync(ct).ConfigureAwait(false))
        {
            directory.RaiseChanged(change);
        }

        foreach (var id in users)
        {
            if (await FindUserAsync(id, ct).ConfigureAwait(false) is not { Enabled: true, Kind: not (UserKind.Template or UserKind.Script) })
            {
                await sessions.RevokeAllAsync(id, Batch.Ended, null, ct).ConfigureAwait(false);
            }
        }
    }

    private static IdentityChange Normalize(IdentityChange change) => change is IdentityChange.SaveUser save ? save with { User = IdentityRules.Normalize(save.User) } : change with { };

    private async Task<IReadOnlyList<IdentityFinding>> CheckAsync(IdentityDbContext db, List<IdentityChange> changes, UserId? actor, bool versions, CancellationToken ct)
    {
        var users = await db.Users.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var stored = await db.IdentityProviders.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return IdentityRules.Check(changes, users.ToDictionary(u => u.Id, AccountState.Of), stored.ToDictionary(p => p.Id, ProviderState.Of), actor, clock.GetUtcNow(), versions);
    }

    private async Task<Error?> SaveAsync(IdentityDbContext db, IdentityChange.SaveUser save, Batch batch, CancellationToken ct)
    {
        var user = save.User;
        var now = clock.GetUtcNow();
        var row = await db.Users.AsTracking().FirstOrDefaultAsync(u => u.Id == save.Id, ct).ConfigureAwait(false);
        var created = row is null || row.DeletedAt is not null;
        var before = created ? null : UserDirectory.MapToUser(row!);
        if (row is null)
        {
            row = new UserEntity { Id = save.Id, RowVersion = 1, CreatedAt = now };
            db.Users.Add(row);
        }

        if (created || user.AuthSource != AuthSource.Local)
        {
            // A new account, one that comes back and one that signs in elsewhere have no local password.
            row.PasswordHash = null;
            row.PasswordChangedAt = null;
            row.MustChangePassword = false;
        }

        if (created)
        {
            row.DeletedAt = null;
            row.LastSignInAt = null;
            row.Login = user.Login;
            row.LoginNorm = user.Login.ToLowerInvariant();
        }

        row.DisplayName = user.DisplayName;
        row.Email = user.Email;
        row.Phone = user.Phone;
        row.Language = user.Language;
        row.TimeZone = user.TimeZone;
        row.Kind = user.Kind.ToString();
        row.Enabled = user.Enabled;
        row.Administrator = user.Administrator;
        row.AuthSource = user.AuthSource.ToString();
        row.ExternalId = user.ExternalId;
        row.ExternalProvider = user.ExternalProvider;
        row.ValidFrom = user.ValidFrom;
        row.ValidUntil = user.ValidUntil;
        row.AllowedClientsJson = JsonSerializer.Serialize(user.AllowedClients!.Order().Select(c => c.ToString()));
        row.AllowedWorkstationsJson = JsonSerializer.Serialize(user.AllowedWorkstations);
        row.SessionPolicyJson = JsonSerializer.Serialize(user.SessionPolicy);
        row.MfaPolicy = user.Mfa.ToString();
        row.Notes = user.Notes;
        row.UpdatedAt = now;
        batch.Add(row, before, created ? "Created" : "Updated");
        return null;
    }

    private async Task<Error?> DeleteAsync(IdentityDbContext db, IdentityChange.DeleteUser delete, Batch batch, CancellationToken ct)
    {
        var row = await db.Users.AsTracking().FirstAsync(u => u.Id == delete.Id, ct).ConfigureAwait(false);
        var before = UserDirectory.MapToUser(row);
        row.DeletedAt = clock.GetUtcNow();
        row.UpdatedAt = row.DeletedAt.Value;
        batch.Add(row, before, "Deleted");
        return null;
    }

    private async Task<Error?> SaveAsync(IdentityDbContext db, IdentityChange.SaveProvider save, Func<Guid, CancellationToken, Task<Result<string>>> readSecret, Batch batch, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var row = await db.IdentityProviders.AsTracking().FirstOrDefaultAsync(p => p.Id == save.Id, ct).ConfigureAwait(false);
        var action = row is null ? "created" : "updated";
        if (row is null)
        {
            row = new IdentityProviderEntity { Id = save.Id, CreatedAt = now };
            db.IdentityProviders.Add(row);
        }

        var old = row.SecretId;
        if (save.NewSecret)
        {
            if (!(await readSecret(save.Id, ct).ConfigureAwait(false)).TryGetValue(out var secret, out var unreadable))
            {
                return unreadable;
            }

            // A new vault secret, never a changed one: the old value stays until the commit.
            if (!(await providers.StoreSecretAsync(save.Id, null, secret, ct).ConfigureAwait(false)).TryGetValue(out var id, out var refused))
            {
                return refused;
            }

            batch.NewSecrets.Add((save.Id, id));
            row.SecretId = id;
        }
        else if (!IdentityRules.UsesSecret(save.Provider))
        {
            row.SecretId = null;
        }

        if (old is { } replaced && replaced != row.SecretId)
        {
            batch.OldSecrets.Add((save.Id, replaced));
        }

        IdentityProviderStore.Apply(row, save.Provider, now);
        row.RowVersion++;
        batch.Add(row, action, save.NewSecret);
        return null;
    }

    private static async Task<Error?> DeleteAsync(IdentityDbContext db, IdentityChange.DeleteProvider delete, Batch batch, CancellationToken ct)
    {
        var row = await db.IdentityProviders.AsTracking().FirstAsync(p => p.Id == delete.Id, ct).ConfigureAwait(false);
        db.IdentityProviders.Remove(row);
        await db.ExternalIdentities.Where(e => e.ProviderId == delete.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (row.SecretId is { } secret)
        {
            batch.OldSecrets.Add((delete.Id, secret));
        }

        batch.Add(row, "deleted", false);
        return null;
    }

    /// <summary>U8, U9: a refused attempt on a protected account is recorded, as for a direct change.</summary>
    private async Task AuditDeniedAsync(IdentityFinding broken, ChangeContext context, CancellationToken ct)
    {
        if (broken.Error.Kind != ErrorKind.Forbidden)
        {
            return;
        }

        var (action, subject) = broken.Change switch
        {
            IdentityChange.SaveUser save => (save.ExpectedVersion is null ? "identity.userCreated" : "identity.userUpdated", (UserId?)save.Id),
            IdentityChange.DeleteUser delete => ("identity.userDeleted", delete.Id),
            _ => ("identity.providerChanged", null),
        };
        await auditor.RecordAsync(action, IdentityAuditOutcome.Denied, context.Actor, subject, IdentityAuditSeverity.Sensitive, ct, context.Comment,
            ("origin", context.Origin), ("code", broken.Error.Code.Value)).ConfigureAwait(false);
    }

    /// <summary>What a prepared publish still has to do.</summary>
    private sealed class Batch(IdentityConfiguration owner, ChangeContext context, IDisposable lease) : IPreparedIdentityBatch
    {
        public const string Ended = "Account disabled, deleted or privileges changed by a published configuration";

        private readonly List<(UserEntity Row, User? Before, string Change)> _users = [];
        private readonly List<(IdentityProviderEntity Row, string Action, bool NewSecret)> _providers = [];

        public List<(Guid Provider, Guid Secret)> NewSecrets { get; } = [];

        public List<(Guid Provider, Guid Secret)> OldSecrets { get; } = [];

        public IReadOnlyDictionary<UserId, User> Users { get; private set; } = new Dictionary<UserId, User>();

        public IReadOnlyDictionary<Guid, IdentityProvider> Providers { get; private set; } = new Dictionary<Guid, IdentityProvider>();

        public void Add(UserEntity row, User? before, string change) => _users.Add((row, before, change));

        public void Add(IdentityProviderEntity row, string action, bool newSecret) => _providers.Add((row, action, newSecret));

        /// <summary>The rows have their final versions.</summary>
        public void Saved()
        {
            Users = _users.Where(u => u.Row.DeletedAt is null).ToDictionary(u => u.Row.Id, u => UserDirectory.MapToUser(u.Row));
            Providers = _providers.Where(p => p.Action != "deleted").ToDictionary(p => p.Row.Id, p => IdentityProviderStore.ToModel(p.Row));
        }

        public async Task CompleteAsync()
        {
            foreach (var (row, _, _) in _users)
            {
                owner.PutInCache(row);
            }

            lease.Dispose();

            // Committed: one step that fails must not keep the others from ending the sessions of the next account.
            List<Exception> failures = [];
            foreach (var (row, before, change) in _users)
            {
                await TryAsync(() => FinishAsync(row, before, change), failures).ConfigureAwait(false);
            }

            foreach (var (row, action, newSecret) in _providers)
            {
                await TryAsync(() => owner.AuditProviderAsync(context, row.Id, action, newSecret), failures).ConfigureAwait(false);
            }

            foreach (var (provider, secret) in OldSecrets)
            {
                await TryAsync(() => owner.DeleteSecretAsync(provider, secret), failures).ConfigureAwait(false);
            }

            if (failures.Count > 0)
            {
                throw new AggregateException(failures);
            }
        }

        public async Task AbortAsync()
        {
            lease.Dispose();
            foreach (var (provider, secret) in NewSecrets)
            {
                await owner.DeleteSecretAsync(provider, secret).ConfigureAwait(false);
            }

            NewSecrets.Clear();
        }

        private static async Task TryAsync(Func<Task> step, List<Exception> failures)
        {
            try
            {
                await step().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }

        private async Task FinishAsync(UserEntity row, User? before, string change)
        {
            var after = UserDirectory.MapToUser(row);
            var demoted = before is { Administrator: true } && !after.Administrator;
            if (row.DeletedAt is not null || !after.Enabled || demoted || after.Kind is UserKind.Template or UserKind.Script)
            {
                await owner.RevokeAsync(row.Id, context.Actor).ConfigureAwait(false);
            }

            owner.Raise(new UserChangedEventArgs(row.Id, change));
            await owner.AuditUserAsync(context, before, after, change).ConfigureAwait(false);
        }
    }

    private void PutInCache(UserEntity row) => cache.Put(row);

    private void Raise(UserChangedEventArgs change) => directory.RaiseChanged(change);

    private Task<int> RevokeAsync(UserId user, UserId? actor) => sessions.RevokeAllAsync(user, Batch.Ended, actor, CancellationToken.None);

    private Task DeleteSecretAsync(Guid provider, Guid secret) => providers.DeleteSecretAsync(provider, secret, CancellationToken.None);

    private Task AuditProviderAsync(ChangeContext context, Guid provider, string action, bool newSecret) =>
        auditor.RecordAsync("identity.providerChanged", IdentityAuditOutcome.Success, context.Actor, null, IdentityAuditSeverity.Sensitive, CancellationToken.None, context.Comment,
            ("providerId", provider.ToString()), ("action", action), ("origin", context.Origin), ("secretChanged", newSecret ? "true" : "false")).AsTask();

    /// <summary>Who changed whose account; the fields are in the configuration version, only the privileges are named here.</summary>
    private Task AuditUserAsync(ChangeContext context, User? before, User after, string change)
    {
        var sensitive = after.Administrator || before?.Administrator == true || before is not null && before.AuthSource != after.AuthSource;
        var action = change switch { "Created" => "identity.userCreated", "Deleted" => "identity.userDeleted", _ => "identity.userUpdated" };
        return auditor.RecordAsync(action, IdentityAuditOutcome.Success, context.Actor, after.Id, sensitive ? IdentityAuditSeverity.Sensitive : IdentityAuditSeverity.Normal,
            CancellationToken.None, context.Comment, ("origin", context.Origin), ("administrator", after.Administrator ? "true" : "false"), ("enabled", after.Enabled ? "true" : "false")).AsTask();
    }
}
