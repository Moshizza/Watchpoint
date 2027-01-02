using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Format;
using Watchpoint.PushRelay.Requests;
using Watchpoint.PushRelay.Storage;
using Watchpoint.PushRelay.Web;

namespace Watchpoint.PushRelay.Sites;

/// <summary>A licence that was taken back. It is kept longer than any code for it is good.</summary>
internal sealed class RevokedLicence
{
    public required string LicenceId { get; init; }

    public DateTimeOffset RevokedAt { get; init; }
}

/// <summary>The licensing portal says that a licence was taken back (spec PSH §3.9): its sites lose their phones and can send nothing.</summary>
internal sealed partial class LicenceRevocation(RelayDbContext db, RelayKeys keys, RequestSignatures signatures, RequestLimits limits, ILogger<LicenceRevocation> logger)
{
    /// <summary>How long a site whose licence was taken back is told the reason.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(90);

    private const int LongestNumber = 100;

    public async Task<Outcome<None>> RevokeAsync(HttpContext http, CancellationToken ct)
    {
        if (limits.IsClosed(http))
        {
            return Problems.TooManyRequests;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var (request, problem) = await ReceivedRequest.ReadAsync(http.Request, ct);
        problem ??= keys.Registration.TryGetValue(request!.Sender, out var key) ? await signatures.CheckAsync(request, key, ct) : Problems.SignatureRefused;
        if (problem is not null)
        {
            limits.Refused(http);
            return problem;
        }

        if (request!.Read<PushLicenceRevocation>() is not { LicenceId: { Length: > 0 and <= LongestNumber } licence } revocation)
        {
            return Problems.Invalid;
        }

        await LockAsync(db, licence, ct);
        var at = revocation.RevokedAt.ToUniversalTime();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO relay.revoked_licences (licence_id, revoked_at) VALUES ({licence}, {at})
            ON CONFLICT (licence_id) DO UPDATE SET revoked_at = greatest(revoked_licences.revoked_at, excluded.revoked_at)
            """,
            ct);
        var sites = db.Sites.Where(s => s.LicenceId == licence && s.CodeIssuedAt <= at);
        await db.Tokens.Where(t => sites.Any(s => s.Id == t.SiteId)).ExecuteDeleteAsync(ct);
        var count = await sites.ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, at), ct);
        await transaction.CommitAsync(ct);
        LogRevoked(licence, count);
        return default(None);
    }

    /// <summary>A registration and the end of its licence, one after the other.</summary>
    public static Task<int> LockAsync(RelayDbContext db, string licence, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(6103, hashtext({licence}))", ct);

    [LoggerMessage(6105, LogLevel.Information, "Licence {LicenceId} was taken back: {Count} sites can send nothing any more")]
    private partial void LogRevoked(string licenceId, int count);
}
