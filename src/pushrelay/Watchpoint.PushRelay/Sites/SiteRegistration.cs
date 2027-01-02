using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.Licensing.Format;
using Watchpoint.PushRelay.Requests;
using Watchpoint.PushRelay.Storage;
using Watchpoint.PushRelay.Web;

namespace Watchpoint.PushRelay.Sites;

internal sealed record RegisterRequest(string Code);

/// <summary>What a site is told: its id, and the addresses of the relay, the best one first.</summary>
internal sealed record Registered(Guid SiteId, IReadOnlyList<string> Endpoints);

/// <summary>Registers a site with the code that the licensing portal gave it (spec PSH §3.1).</summary>
internal sealed partial class SiteRegistration(RelayDbContext db, RelayKeys keys, RequestSignatures signatures, RequestLimits limits, IOptions<RelayOptions> options, TimeProvider time, ILogger<SiteRegistration> logger)
{
    public async Task<Outcome<Registered>> RegisterAsync(HttpContext http, CancellationToken ct)
    {
        if (!limits.MayRegister(http))
        {
            return Problems.TooManyRequests;
        }

        var (request, unread) = await ReceivedRequest.ReadAsync(http.Request, ct);
        if (unread is not null)
        {
            return unread;
        }

        if (request!.Read<RegisterRequest>() is not { Code: { } text })
        {
            return Problems.Invalid;
        }

        var now = time.GetUtcNow();
        var verified = PushRegistrationCode.Verify(text, keys.Registration);
        if (!verified.IsSuccess || verified.Value.ExpiresAt <= now)
        {
            LogRefused();
            return Problems.CodeRefused;
        }

        // The code alone proves nothing about who sends it: the request is signed with the key that the code names.
        var code = verified.Value;
        if (request.Sender != code.InstallationId)
        {
            return Problems.SignatureRefused;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await signatures.CheckAsync(request, code.PublicKey, ct) is { } problem)
        {
            return problem;
        }

        // Two nodes of a site may register at the same moment.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(6100, hashtext({code.InstallationId}))", ct);
        await LicenceRevocation.LockAsync(db, code.LicenceId, ct);
        if (await db.RevokedLicences.AnyAsync(l => l.LicenceId == code.LicenceId && l.RevokedAt >= code.IssuedAt, ct))
        {
            LogRefused();
            return Problems.LicenceRevoked;
        }

        var site = await db.Sites.SingleOrDefaultAsync(s => s.InstallationId == code.InstallationId, ct);
        if (site is null)
        {
            site = new Site { Id = Guid.NewGuid(), InstallationId = code.InstallationId, LicenceId = code.LicenceId, PublicKey = code.PublicKey, CodeIssuedAt = code.IssuedAt, RegisteredAt = now };
            db.Sites.Add(site);
        }
        else if (code.IssuedAt < site.CodeIssuedAt)
        {
            LogRefused();
            return Problems.CodeRefused;
        }
        else
        {
            (site.LicenceId, site.PublicKey, site.CodeIssuedAt, site.RevokedAt) = (code.LicenceId, code.PublicKey, code.IssuedAt, null);
        }

        // A new code does not switch it on again.
        if (site.DisabledAt is not null)
        {
            return Problems.SiteDisabled;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        LogRegistered(site.Id);
        return new Registered(site.Id, options.Value.PublicUrls);
    }

    [LoggerMessage(6100, LogLevel.Information, "Site {SiteId} registered")]
    private partial void LogRegistered(Guid siteId);

    [LoggerMessage(6101, LogLevel.Warning, "A registration was refused: its code is not valid, or not any more")]
    private partial void LogRefused();
}
