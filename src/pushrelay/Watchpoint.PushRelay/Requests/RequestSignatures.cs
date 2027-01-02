using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Format;
using Watchpoint.PushRelay.Sites;
using Watchpoint.PushRelay.Storage;
using Watchpoint.PushRelay.Web;

namespace Watchpoint.PushRelay.Requests;

/// <summary>A request that was taken. It is remembered until its time alone would refuse it.</summary>
internal sealed class TakenRequest
{
    /// <summary>The hash of what was signed.</summary>
    public required byte[] Hash { get; init; }

    public DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// Who sent a request, and that it is the first time (spec PSH §3.2). What was taken is in the database: the instances of both regions answer
/// for the same sites.
/// </summary>
internal sealed class RequestSignatures(RelayDbContext db, RequestLimits limits, TimeProvider time)
{
    public static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);

    /// <summary>The clocks of two instances are not the same: what one of them still takes, the other must not have forgotten.</summary>
    public static readonly TimeSpan Reserve = TimeSpan.FromMinutes(1);

    /// <param name="http">The request.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="alsoDisabled">Whether a site may do it that the staff switched off, or whose licence was taken back.</param>
    /// <returns>The site that sent the request, and the request.</returns>
    public async Task<Outcome<(Site Site, ReceivedRequest Request)>> FromSiteAsync(HttpContext http, CancellationToken ct, bool alsoDisabled = false)
    {
        if (limits.IsClosed(http))
        {
            return Problems.TooManyRequests;
        }

        var (request, problem) = await ReceivedRequest.ReadAsync(http.Request, ct);
        var site = problem is null && Guid.TryParseExact(request!.Sender, "D", out var id) ? await db.Sites.SingleOrDefaultAsync(s => s.Id == id, ct) : null;
        problem ??= site is null ? Problems.SignatureRefused : await CheckAsync(request!, site.PublicKey, ct);
        if (problem is not null)
        {
            limits.Refused(http);
            return problem;
        }

        if (!alsoDisabled && (site!.DisabledAt ?? site.RevokedAt) is not null)
        {
            return site.DisabledAt is null ? Problems.LicenceRevoked : Problems.SiteDisabled;
        }

        return limits.MayAsk(site!.Id) ? (site, request!) : Problems.TooManyRequests;
    }

    /// <summary>Checks the signature and notes the request, in the caller's transaction when there is one.</summary>
    /// <returns>Why it is refused, or <see langword="null"/>.</returns>
    public async Task<Problem?> CheckAsync(ReceivedRequest request, byte[] publicKey, CancellationToken ct)
    {
        var content = request.SignedContent();
        if (!Signatures.Verify(content, request.Signature, publicKey))
        {
            return Problems.SignatureRefused;
        }

        // Only the site itself learns that its clock is wrong.
        var sentAt = DateTimeOffset.FromUnixTimeMilliseconds(request.Milliseconds);
        if ((time.GetUtcNow() - sentAt).Duration() > Skew)
        {
            return Problems.SignatureClock;
        }

        var taken = new TakenRequest { Hash = SHA256.HashData(content), ExpiresAt = sentAt + Skew + Reserve };
        return await db.Database.ExecuteSqlAsync($"INSERT INTO relay.taken_requests (hash, expires_at) VALUES ({taken.Hash}, {taken.ExpiresAt}) ON CONFLICT DO NOTHING", ct) == 1
            ? null
            : Problems.SignatureRefused;
    }
}
