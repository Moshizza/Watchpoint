using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Accounts;

/// <summary>A program of the company that brings orders, e.g. the ERP. It signs in with a token and can do nothing else.</summary>
internal sealed class ServiceAccount
{
    public Guid Id { get; init; }

    public required string Name { get; init; }

    /// <summary>SHA-256 of the token, which is shown once.</summary>
    public required byte[] TokenHash { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? DisabledAt { get; set; }
}

internal sealed record NewServiceAccount(string Name);

internal sealed record ServiceAccountView(Guid Id, string Name, DateTimeOffset CreatedAt, bool Disabled, string? Token = null);

/// <summary>Service accounts and their tokens (spec LPT §5).</summary>
internal sealed class ServiceAccounts(PortalDbContext db, TimeProvider time)
{
    // Tells people, and programs that look for lost secrets, what it is.
    private const string Prefix = "wpp_";

    public async Task<IReadOnlyList<ServiceAccountView>> ListAsync(CancellationToken ct) =>
        await db.ServiceAccounts.AsNoTracking().OrderBy(a => a.Id).Select(a => new ServiceAccountView(a.Id, a.Name, a.CreatedAt, a.DisabledAt != null, null)).ToListAsync(ct);

    public async Task<Outcome<ServiceAccountView>> AddAsync(Actor actor, NewServiceAccount request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200)
        {
            return Problems.Invalid;
        }

        var token = Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var account = new ServiceAccount { Id = Guid.CreateVersion7(time.GetUtcNow()), Name = request.Name.Trim(), TokenHash = Hash(token), CreatedAt = time.GetUtcNow() };
        db.ServiceAccounts.Add(account);
        db.Record(time.GetUtcNow(), actor.UserId, "serviceAccount.created", account.Id);
        await db.SaveChangesAsync(ct);
        return new ServiceAccountView(account.Id, account.Name, account.CreatedAt, false, token);
    }

    /// <summary>Ends the token for good; a new one is a new account.</summary>
    public async Task<Outcome<None>> DisableAsync(Actor actor, Guid id, CancellationToken ct)
    {
        if (await db.ServiceAccounts.SingleOrDefaultAsync(a => a.Id == id, ct) is not { } account)
        {
            return Problems.NotFound;
        }

        if (account.DisabledAt is null)
        {
            account.DisabledAt = time.GetUtcNow();
            db.Record(time.GetUtcNow(), actor.UserId, "serviceAccount.disabled", id);
            await db.SaveChangesAsync(ct);
        }

        return default(None);
    }

    /// <summary>The account of a token, or <see langword="null"/>.</summary>
    public async Task<Actor?> FindAsync(string token, CancellationToken ct)
    {
        if (token.Length != Prefix.Length + 64 || !token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var hash = Hash(token);
        return await db.ServiceAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.TokenHash == hash && a.DisabledAt == null, ct) is { } account
            ? new Actor(account.Id, account.Name, null, null, FrozenSet<string>.Empty) { IsService = true }
            : null;
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
