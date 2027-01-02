using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Push;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Channels.Push;

/// <summary>What only the vault has of a phone: its key, and its token of Apple or Google.</summary>
internal sealed record PhoneSecret(byte[] Key, string DeviceToken)
{
    public const int KeyLength = 32;

    public static PhoneSecret New(string deviceToken) => new(RandomNumberGenerator.GetBytes(KeyLength), deviceToken);

    public byte[] ToBytes() => Encoding.UTF8.GetBytes(Base64Url.EncodeToString(Key) + "." + DeviceToken);

    public static PhoneSecret Read(ReadOnlySpan<byte> value)
    {
        var text = Encoding.UTF8.GetString(value);
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        return new PhoneSecret(Base64Url.DecodeFromChars(text.AsSpan(0, dot)), text[(dot + 1)..]);
    }
}

/// <summary>
/// The phones of the users (spec PSH §4.3). What the relay does not know yet is pending and tried again; what is removed here waits in a list until the
/// relay has removed it too.
/// </summary>
internal sealed class PushPhones(IDbContextFactory<NotificationsDbContext> factory, PushSite site, IUserDirectory users, TimeProvider time, ISecretVault? vault = null) : IPushPhones
{
    public const int PerUser = 10;

    /// <summary>The most that the relay takes in one call.</summary>
    public const int PerCall = 500;

    /// <summary>How often the relay hears that a phone is still there; it forgets one after 90 days.</summary>
    public static readonly TimeSpan RenewEvery = TimeSpan.FromDays(7);

    /// <summary>A phone that is so new stays: this node may not know yet that its user was created or switched on.</summary>
    public static readonly TimeSpan JustRegistered = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _forgotten = TimeSpan.FromDays(90);

    public async Task<Result<PushPhoneKey>> RegisterAsync(UserId user, PushPhoneRegistration phone, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(phone);
        if (phone.DeviceToken is not { Length: > 0 and <= 4096 } || phone.DeviceToken.Any(c => c is <= ' ' or > '~') || phone.AppBundle is not { Length: > 0 and <= 200 }
            || !Enum.IsDefined(phone.Platform) || phone.Language is not ("en" or "fr" or "ar"))
        {
            return Error.Unprocessable(NotificationErrors.PushPhoneInvalid);
        }

        if (vault is null)
        {
            return Error.Unavailable(NotificationErrors.PushNoKey);
        }

        var id = Guid.CreateVersion7();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{phone.Platform}\n{phone.DeviceToken}")));
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var own = await db.PushPhones.AsNoTracking().Where(p => p.UserId == user.Value).Select(p => new { p.Id, p.DeviceHash }).ToListAsync(ct).ConfigureAwait(false);
            if ((own.Find(p => p.Id == phone.Id) ?? own.Find(p => p.DeviceHash == hash)) is { } before)
            {
                id = before.Id;
            }
            else if (own.Count >= PerUser)
            {
                return Error.Unprocessable(NotificationErrors.PushTooManyPhones);
            }
        }

        var secret = PhoneSecret.New(phone.DeviceToken);
        var stored = await vault.CreateAsync($"notifications.push.{id:N}.{Guid.NewGuid():N}", SecretKind.Token, Owner(id), secret.ToBytes(), null, ct).ConfigureAwait(false);
        if (!stored.TryGetValue(out var secretId, out var error))
        {
            return error;
        }

        List<(Guid Phone, Guid Secret)> old;
        try
        {
            old = await StoreAsync(id, user, phone, hash, secretId, ct).ConfigureAwait(false);
        }
        catch
        {
            await vault.DeleteAsync(secretId, Owner(id), CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        await DeleteSecretsAsync(old).ConfigureAwait(false);
        var known = await TellAsync(id, ct).ConfigureAwait(false);
        return new PushPhoneKey(id, Base64Url.EncodeToString(secret.Key), !known.IsSuccess);
    }

    public async Task<bool> RemoveAsync(UserId user, Guid phone, CancellationToken ct) => await RemoveAsync(p => p.Where(x => x.Id == phone && x.UserId == user.Value), atRelay: true, ct).ConfigureAwait(false) > 0;

    public async Task<IReadOnlyList<PushPhone>> ListAsync(UserId user, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return [.. (await db.PushPhones.AsNoTracking().Where(p => p.UserId == user.Value).ToListAsync(ct).ConfigureAwait(false)).OrderBy(p => p.RegisteredAt)
            .Select(p => new PushPhone(p.Id, (PushPlatform)p.Platform, p.RegisteredAt, p.RelayToken is null, p.RelayToken is null ? p.Problem : null))];
    }

    /// <summary>Counts the phones, and those that the relay does not know.</summary>
    public async Task<(int All, int Pending)> CountAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return (await db.PushPhones.CountAsync(ct).ConfigureAwait(false), await db.PushPhones.CountAsync(p => p.RelayToken == null, ct).ConfigureAwait(false));
    }

    /// <summary>Counts the phones that the relay does not know although they are here for more than an hour.</summary>
    public async Task<int> CountLongPendingAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var hour = time.GetUtcNow().AddHours(-1);
        return await db.PushPhones.CountAsync(p => p.RelayToken == null && p.Attempts > 0 && p.RegisteredAt < hour, ct).ConfigureAwait(false);
    }

    /// <summary>Tells the relay about a phone.</summary>
    /// <returns>The token under which the relay knows it.</returns>
    public async Task<Result<string>> TellAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        if (await db.PushPhones.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false) is not { } phone)
        {
            return Error.Unprocessable(NotificationErrors.RecipientNoAddress);
        }

        if (phone.RelayToken is { } known)
        {
            return known;
        }

        // For as long as it takes no other node does the same.
        await db.PushPhones.Where(p => p.Id == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.NextAttemptAt, time.GetUtcNow() + _lease), ct).ConfigureAwait(false);
        var asked = (await ReadAsync(phone, ct).ConfigureAwait(false)).TryGetValue(out var secret, out var unread)
            ? await site.AskAsync<TokenCall, TokenAnswer>("/v1/tokens", new TokenCall((PushPlatform)phone.Platform, secret.DeviceToken, phone.AppBundle, phone.Language), ct).ConfigureAwait(false)
            : unread;
        var now = time.GetUtcNow();
        if (asked.TryGetValue(out var answer, out var error) && answer.RelayToken is { Length: > 0 } token)
        {
            // Not for a phone that was removed or registered anew meanwhile.
            if (await db.PushPhones.Where(p => p.Id == id && p.SecretId == phone.SecretId).ExecuteUpdateAsync(s => s.SetProperty(p => p.RelayToken, token).SetProperty(p => p.RenewedAt, now)
                .SetProperty(p => p.Attempts, 0).SetProperty(p => p.Problem, (string?)null), CancellationToken.None).ConfigureAwait(false) == 0)
            {
                db.PushRemovals.Add(new PushRemovalRecord { RelayToken = token, RemovedAt = now });
                await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                return Error.Unprocessable(NotificationErrors.RecipientNoAddress);
            }

            return token;
        }

        error ??= Error.Unavailable(NotificationErrors.PushUnreachable);
        var (problem, next) = (error.Code.Value, now + Pause(phone.Attempts));
        await db.PushPhones.Where(p => p.Id == id && p.RelayToken == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Problem, problem).SetProperty(p => p.Attempts, p => p.Attempts + 1).SetProperty(p => p.NextAttemptAt, next), ct).ConfigureAwait(false);
        return error;
    }

    /// <summary>The relay does not know a token any more: the phone is pending again.</summary>
    public async Task ForgetTokensAsync(IReadOnlyCollection<string> tokens, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await db.PushPhones.Where(p => tokens.Contains(p.RelayToken!))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.RelayToken, (string?)null).SetProperty(p => p.Attempts, 0).SetProperty(p => p.NextAttemptAt, now), ct).ConfigureAwait(false);
    }

    /// <summary>Tells the relay about the phones that wait. It stops when the relay takes none of them.</summary>
    public async Task TellPendingAsync(CancellationToken ct)
    {
        List<Guid> due;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var now = time.GetUtcNow();
            due = await db.PushPhones.AsNoTracking().Where(p => p.RelayToken == null && p.NextAttemptAt <= now).OrderBy(p => p.NextAttemptAt).Take(PerCall).Select(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        }

        foreach (var phone in due)
        {
            var told = await TellAsync(phone, ct).ConfigureAwait(false);
            if (!told.IsSuccess && told.Error.Code.Value is not (NotificationErrors.PushTooManyPhones or NotificationErrors.PushPhoneInvalid or NotificationErrors.PushNoKey
                or NotificationErrors.PushPhoneGone or NotificationErrors.RecipientNoAddress))
            {
                return;
            }
        }
    }

    /// <summary>Asks a relay that refused the site something that it answers only when it does so no more, also when there is no phone.</summary>
    public async Task AskWhetherRefusedAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var token = await db.PushPhones.AsNoTracking().Where(p => p.RelayToken != null).Select(p => p.RelayToken).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        await site.AskAsync<TokensCall, RenewAnswer>("/v1/tokens/renew", new TokensCall([token ?? "none"]), ct).ConfigureAwait(false);
    }

    /// <summary>Renews the tokens of the week (spec PSH §3.3).</summary>
    public async Task RenewAsync(CancellationToken ct)
    {
        while (true)
        {
            var now = time.GetUtcNow();
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var old = now - RenewEvery;
            var tokens = await db.PushPhones.AsNoTracking().Where(p => p.RelayToken != null && p.RenewedAt <= old).OrderBy(p => p.RenewedAt).Take(PerCall).Select(p => p.RelayToken!).ToListAsync(ct).ConfigureAwait(false);
            if (tokens.Count == 0 || !(await site.AskAsync<TokensCall, RenewAnswer>("/v1/tokens/renew", new TokensCall(tokens), ct).ConfigureAwait(false)).TryGetValue(out var answer, out _))
            {
                return;
            }

            await ForgetTokensAsync([.. answer.Unknown ?? []], ct).ConfigureAwait(false);
            await db.PushPhones.Where(p => tokens.Contains(p.RelayToken!)).ExecuteUpdateAsync(s => s.SetProperty(p => p.RenewedAt, now), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Removes at the relay what is removed here.</summary>
    public async Task TellRemovedAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var forgotten = time.GetUtcNow() - _forgotten;
        await db.PushRemovals.Where(r => r.RemovedAt < forgotten).ExecuteDeleteAsync(ct).ConfigureAwait(false); // The relay has forgotten them by itself.
        while (true)
        {
            var tokens = await db.PushRemovals.AsNoTracking().OrderBy(r => r.RemovedAt).Take(PerCall).Select(r => r.RelayToken).ToListAsync(ct).ConfigureAwait(false);
            if (tokens.Count == 0 || !(await site.AskAsync<TokensCall, NoAnswer>("/v1/tokens/remove", new TokensCall(tokens), ct, alsoWhenRefused: true).ConfigureAwait(false)).IsSuccess)
            {
                return;
            }

            await db.PushRemovals.Where(r => tokens.Contains(r.RelayToken)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Removes the phones of users who are deleted, switched off or expired (spec PSH §5).</summary>
    public async Task RemoveOfFormerUsersAsync(CancellationToken ct)
    {
        List<Guid> owners;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            owners = await db.PushPhones.AsNoTracking().Select(p => p.UserId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        }

        var now = time.GetUtcNow();
        var settled = now - JustRegistered;
        bool? loaded = null;
        foreach (var owner in owners)
        {
            var gone = users.Get(UserId.From(owner)).TryGetValue(out var user, out _)
                ? !user.Enabled || (user.ValidUntil is { } until && until <= now)
                : loaded ??= users.Query(new UserQuery(), new PageRequest(1)).Items.Count > 0; // Nobody at all: the directory is not loaded yet.
            if (gone)
            {
                await RemoveAsync(p => p.Where(x => x.UserId == owner && x.RegisteredAt <= settled), atRelay: true, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Gets the key and the device token of a phone. One whose key the vault no longer has can never be told anything: it is removed, and the app registers
    /// it again. When the vault cannot read a key now, that says nothing about the phone.
    /// </summary>
    public async Task<Result<PhoneSecret>> ReadAsync(PushPhoneRecord phone, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(phone);
        if (vault is null)
        {
            return Error.Unavailable(NotificationErrors.PushNoKey);
        }

        if (!(await vault.ReadAsync(SecretId.From(phone.SecretId), Owner(phone.Id), "notifications.push", ct).ConfigureAwait(false)).TryGetValue(out var value, out var error))
        {
            // Registered anew meanwhile, the phone has another key.
            return error.Code.Value == SecretsErrors.NotFoundCode && await RemoveAsync(p => p.Where(x => x.Id == phone.Id && x.SecretId == phone.SecretId), atRelay: true, ct).ConfigureAwait(false) > 0
                ? Error.Unprocessable(NotificationErrors.PushPhoneGone)
                : Error.Unavailable(NotificationErrors.PushNoKey);
        }

        using (value)
        {
            return value.Use(PhoneSecret.Read);
        }
    }

    /// <summary>Removes phones here; at the relay with the next run of <see cref="PushKeeper"/>.</summary>
    public async Task<int> RemoveAsync(Func<IQueryable<PushPhoneRecord>, IQueryable<PushPhoneRecord>> which, bool atRelay, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(which);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var phones = await which(db.PushPhones.AsTracking()).ToListAsync(ct).ConfigureAwait(false);
        if (phones.Count == 0)
        {
            return 0;
        }

        db.PushPhones.RemoveRange(phones);
        if (atRelay)
        {
            db.PushRemovals.AddRange(Removals(phones));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await DeleteSecretsAsync(phones.Select(p => (p.Id, p.SecretId))).ConfigureAwait(false);
        return phones.Count;
    }

    private static SecretOwner Owner(Guid phone) => new(NotificationsDbContext.ModuleName, phone);

    private static TimeSpan Pause(int attempts) => TimeSpan.FromMinutes(Math.Min(60, 1 << Math.Min(attempts, 6)));

    private IEnumerable<PushRemovalRecord> Removals(IEnumerable<PushPhoneRecord> phones) =>
        phones.Where(p => p.RelayToken is not null).Select(p => new PushRemovalRecord { RelayToken = p.RelayToken!, RemovedAt = time.GetUtcNow() });

    private async Task<List<(Guid Phone, Guid Secret)>> StoreAsync(Guid id, UserId user, PushPhoneRegistration phone, string hash, SecretId secret, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Also the same phone of somebody who used it before: it must not get that person's messages any more.
        var before = await db.PushPhones.AsNoTracking().Where(p => p.Id == id || p.DeviceHash == hash).ToListAsync(ct).ConfigureAwait(false);
        var ids = before.ConvertAll(p => p.Id);
        await db.PushPhones.Where(p => ids.Contains(p.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        db.PushRemovals.AddRange(Removals(before));
        var now = time.GetUtcNow();
        db.PushPhones.Add(new PushPhoneRecord
        {
            Id = id,
            UserId = user.Value,
            Platform = (short)phone.Platform,
            AppBundle = phone.AppBundle,
            Language = phone.Language,
            DeviceHash = hash,
            SecretId = secret.Value,
            RegisteredAt = now,
            RenewedAt = now,
            NextAttemptAt = now,
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return before.ConvertAll(p => (p.Id, p.SecretId));
    }

    private async Task DeleteSecretsAsync(IEnumerable<(Guid Phone, Guid Secret)> secrets)
    {
        foreach (var (phone, secret) in secrets)
        {
            if (vault is not null)
            {
                await vault.DeleteAsync(SecretId.From(secret), Owner(phone), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
