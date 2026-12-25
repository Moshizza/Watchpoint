using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.SignIn;

/// <summary>Starts, finds and ends sessions (spec LPT §4): 8 hours at most, 30 minutes without a request, 10 minutes for a sign-in.</summary>
internal sealed class SessionStore(PortalDbContext db, TimeProvider time)
{
    /// <summary>With this prefix a browser takes the cookie over https only, for this host only.</summary>
    public const string Cookie = "__Host-portal";

    public static readonly TimeSpan Longest = TimeSpan.FromHours(8);
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan LongestSignIn = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan _keep = TimeSpan.FromDays(30);
    private static readonly TimeSpan _seenEvery = TimeSpan.FromMinutes(1);

    /// <summary>Starts a session in place of the one the browser has, always under a new value.</summary>
    public async Task StartAsync(HttpContext context, Guid userId, SessionStage stage, CancellationToken ct)
    {
        await EndCurrentAsync(context, ct);
        var value = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        await db.Sessions.Where(s => s.UserId == userId && s.CreatedAt < now - _keep).ExecuteDeleteAsync(ct);
        db.Sessions.Add(new PortalSession { Id = Hash(value), UserId = userId, Stage = stage, CreatedAt = now, LastSeenAt = now });
        await db.SaveChangesAsync(ct);
        context.Response.Cookies.Append(Cookie, value, CookieSettings());
    }

    /// <summary>The valid session of the request, or <see langword="null"/>.</summary>
    public async Task<CurrentSession?> FindAsync(HttpContext context, CancellationToken ct)
    {
        if (!context.Request.Cookies.TryGetValue(Cookie, out var value) || value.Length != 64)
        {
            return null;
        }

        var id = Hash(value);
        var now = time.GetUtcNow();
        var found = await (
            from session in db.Sessions.AsNoTracking()
            join user in db.Users.AsNoTracking() on session.UserId equals user.Id
            where session.Id == id && session.EndedAt == null && user.DisabledAt == null
                && (user.Organisation == null || user.Organisation.DisabledAt == null)
                && (session.Stage != SessionStage.Complete || user.TwoFactorEnabled || user.Organisation == null || !user.Organisation.RequireSecondFactor)
            select new
            {
                session.UserId,
                session.Stage,
                session.CreatedAt,
                session.LastSeenAt,
                user.DisplayName,
                user.OrganisationId,
                Kind = user.Organisation == null ? (OrganisationKind?)null : user.Organisation.Kind,
                Roles = user.Roles.Select(r => r.Role).ToList(),
            }).SingleOrDefaultAsync(ct);
        if (found is null || now - found.CreatedAt >= (found.Stage == SessionStage.Complete ? Longest : LongestSignIn) || now - found.LastSeenAt >= Idle)
        {
            return null;
        }

        if (now - found.LastSeenAt >= _seenEvery)
        {
            await db.Sessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAt, now), ct);
        }

        return new CurrentSession(id, found.UserId, found.Stage, found.Stage == SessionStage.Complete
            ? new Actor(found.UserId, found.DisplayName, found.OrganisationId, found.Kind, found.Roles.ToFrozenSet(StringComparer.Ordinal))
            : null);
    }

    public async Task EndCurrentAsync(HttpContext context, CancellationToken ct)
    {
        if (context.Features.Get<CurrentSession>() is { } current)
        {
            await EndAsync(db.Sessions.Where(s => s.Id == current.Id), ct);
            context.Features.Set<CurrentSession>(null);
        }

        context.Response.Cookies.Delete(Cookie, CookieSettings());
    }

    /// <summary>Ends every session of a person: after a new password, a lost second factor or when the account is disabled.</summary>
    public Task EndAllAsync(Guid userId, CancellationToken ct) => EndAsync(db.Sessions.Where(s => s.UserId == userId), ct);

    /// <summary>Ends the sessions of the people of an organisation who have no second factor: it asks for one from now on.</summary>
    public Task EndWithoutSecondFactorAsync(Guid organisationId, CancellationToken ct) =>
        EndAsync(db.Sessions.Where(s => db.Users.Any(u => u.Id == s.UserId && u.OrganisationId == organisationId && !u.TwoFactorEnabled)), ct);

    private async Task EndAsync(IQueryable<PortalSession> sessions, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await sessions.Where(s => s.EndedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.EndedAt, now), ct);
    }

    // Lax, not Strict: the browser comes back from the company's sign-in provider, which is another site. Every change needs the
    // antiforgery token besides.
    private static CookieOptions CookieSettings() => new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", IsEssential = true };

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.ASCII.GetBytes(value));
}
