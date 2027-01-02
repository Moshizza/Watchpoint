using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Notifications;
using Watchpoint.Portal.Push;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Sites;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Issuance;

internal sealed record LicenceRow(string LicenceId, int Version, string InstallationId, string SiteName, Guid CustomerId, string CustomerName, DateTimeOffset IssuedAt, DateTimeOffset? RevokedAt);

/// <summary><paramref name="Reason"/> is for the team and stays in the portal.</summary>
internal sealed record Revocation(string Reason);

/// <summary>Has the licences of approved requests signed, hands them out and takes them back (spec LPT §7).</summary>
internal sealed partial class IssueService(
    PortalDbContext db, SiteRegister sites, SignerClient signer, ProductReader product, MailQueue mails, RevocationNotices relay, PortalMeter meter, TimeProvider time, ILogger<IssueService> logger)
{
    private const int PageSize = 100;
    private const int LongestReason = 500;

    /// <summary>
    /// Has the licence of an approved request signed and stores it. While the signer is away the request stays approved, and the next try
    /// sends the same content.
    /// </summary>
    public async Task<Outcome<None>> IssueAsync(Actor actor, Guid id, CancellationToken ct)
    {
        if (await db.Requests.Where(r => r.Id == id).Select(r => (RequestStatus?)r.Status).SingleOrDefaultAsync(ct) is not { } status)
        {
            return Problems.NotFound;
        }

        if (status != RequestStatus.Approved)
        {
            return Problems.Conflict;
        }

        var draft = await db.LicenceDrafts.AsNoTracking().SingleAsync(d => d.RequestId == id, ct);
        var answer = await signer.SignAsync(draft.Payload, ct);
        meter.Answered(answer.Reason);
        if (answer.Signature is not { } signature)
        {
            LogNotSigned(id, answer.Reason);
            if (answer.Reason == StatusCode.AlreadyExists)
            {
                await RenumberAsync(draft, ct);
            }

            return answer.Reason is StatusCode.InvalidArgument or StatusCode.NotFound or StatusCode.AlreadyExists or StatusCode.ResourceExhausted ? Problems.SignerRefused : Problems.SignerUnavailable;
        }

        var document = LicenceFile.Write(draft.Payload, answer.KeyId, signature);
        var read = product.Read(document);
        if (!read.IsSuccess)
        {
            LogNotVerified(id, answer.KeyId, read.Error.Code.Value);
            return Problems.LicenceNotVerified;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var installation = (await sites.LockAsync(draft.InstallationId, ct))!;
        var request = await db.Requests.SingleAsync(r => r.Id == id, ct);
        if (request.Status != RequestStatus.Approved || !await db.LicenceDrafts.AnyAsync(d => d.RequestId == id && d.Version == draft.Version, ct))
        {
            return Problems.Conflict;
        }

        db.Licences.Add(new IssuedLicence
        {
            LicenceId = draft.LicenceId,
            Version = draft.Version,
            InstallationId = installation.Id,
            RequestId = id,
            Edition = read.Value.Payload.Edition,
            Model = read.Value.Payload.Model.Kind,
            Until = DraftView.Until(read.Value.Payload.Model),
            Document = document,
            IssuedAt = read.Value.Payload.IssuedAt,
        });
        request.Status = RequestStatus.Issued;
        request.Revision++;
        db.Record(time.GetUtcNow(), actor.UserId, "licence.issued", id, installation.CustomerId, new { draft.LicenceId, draft.Version, answer.KeyId });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        meter.Reached(RequestStatus.Issued);
        LogIssued(id, draft.LicenceId, draft.Version);
        await TellAsync(request, installation, ct);

        return default(None);
    }

    // Who uploaded a request hears that the licence is there. Nobody asked for a renewal that the team started, so the administrators hear it.
    private async Task TellAsync(LicenceRequest request, Installation installation, CancellationToken ct)
    {
        var started = request.StartedBy is not null;
        var people = await db.Users.Where(u => u.DisabledAt == null && u.LicenceMails && u.Email != null && (started
                ? u.Organisation!.DisabledAt == null && u.Roles.Any(r => r.Role == Roles.CustomerAdmin || r.Role == Roles.PartnerAdmin)
                    && (u.OrganisationId == installation.CustomerId || db.PartnerCustomers.Any(p => p.PartnerId == u.OrganisationId && p.CustomerId == installation.CustomerId))
                : u.Id == request.UploadedBy))
            .Select(u => new { u.Email, u.Language }).ToListAsync(ct);
        foreach (var person in people)
        {
            mails.Send(started ? MailKind.LicenceRenewed : MailKind.LicenceIssued, person.Language, person.Email!, started ? $"/sites/{installation.Id}" : $"/requests/{request.Id}");
        }
    }

    /// <summary>
    /// The licences a person sees, by number with the newest version first, or with <paramref name="newest"/> the ones issued last first.
    /// The next page starts after the last line of this one.
    /// </summary>
    public async Task<IReadOnlyList<LicenceRow>> LicencesAsync(Actor actor, string? installation, string? after, int? version, bool newest, CancellationToken ct)
    {
        var lines =
            from licence in db.Licences
            join site in db.Installations on licence.InstallationId equals site.Id
            join customer in db.OrganisationsOf(actor) on site.CustomerId equals customer.Id
            where installation == null || licence.InstallationId == installation
            select new { Licence = licence, Site = site, Customer = customer };
        if (newest)
        {
            var last = await lines.Where(l => l.Licence.LicenceId == after && l.Licence.Version == version).Select(l => (DateTimeOffset?)l.Licence.IssuedAt).SingleOrDefaultAsync(ct);
            lines = lines
                .Where(l => last == null || l.Licence.IssuedAt < last || (l.Licence.IssuedAt == last
                    && (EF.Functions.Collate(l.Licence.LicenceId, "C").CompareTo(after) > 0 || (l.Licence.LicenceId == after && l.Licence.Version < version))))
                .OrderByDescending(l => l.Licence.IssuedAt).ThenBy(l => EF.Functions.Collate(l.Licence.LicenceId, "C")).ThenByDescending(l => l.Licence.Version);
        }
        else
        {
            lines = lines
                .Where(l => after == null || EF.Functions.Collate(l.Licence.LicenceId, "C").CompareTo(after) > 0 || (l.Licence.LicenceId == after && l.Licence.Version < version))
                .OrderBy(l => EF.Functions.Collate(l.Licence.LicenceId, "C")).ThenByDescending(l => l.Licence.Version);
        }

        return await lines.Take(PageSize)
            .Select(l => new LicenceRow(l.Licence.LicenceId, l.Licence.Version, l.Site.Id, l.Site.Name, l.Customer.Id, l.Customer.Name, l.Licence.IssuedAt, l.Licence.RevokedAt)).ToListAsync(ct);
    }

    /// <summary>The text of the <c>.wplic</c>. A licence that was taken back is not handed out any more.</summary>
    public async Task<Outcome<string>> DocumentAsync(Actor actor, string licence, int version, CancellationToken ct) => await db.Licences
        .Where(l => l.LicenceId == licence && l.Version == version && l.RevokedAt == null
            && db.Installations.Any(i => i.Id == l.InstallationId && db.OrganisationsOf(actor).Any(o => o.Id == i.CustomerId)))
        .Select(l => l.Document).SingleOrDefaultAsync(ct) is { } document ? document : Problems.NotFound;

    /// <summary>Takes a licence back, with all its versions. A site that checks in hears it; one that does not keeps working.</summary>
    public async Task<Outcome<None>> RevokeAsync(Actor actor, string licence, Revocation revocation, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(revocation.Reason) || revocation.Reason.Length > LongestReason || revocation.Reason.Any(char.IsControl))
        {
            return Problems.Invalid;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await db.Licences.Where(l => l.LicenceId == licence).Select(l => l.InstallationId).FirstOrDefaultAsync(ct) is not { } installationId)
        {
            return Problems.NotFound;
        }

        var installation = (await sites.LockAsync(installationId, ct))!;
        var now = time.GetUtcNow();
        if (await db.Licences.Where(l => l.LicenceId == licence && l.RevokedAt == null).ExecuteUpdateAsync(l => l.SetProperty(x => x.RevokedAt, now), ct) == 0)
        {
            return Problems.Conflict;
        }

        db.Record(now, actor.UserId, "licence.revoked", null, installation.CustomerId, new { licenceId = licence, installation = installationId, reason = revocation.Reason });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        LogRevoked(licence, actor.UserId);
        relay.Wake();
        return default(None);
    }

    // The signer knows this number with another content: the portal's database is older than the signer's file, as after a restore.
    // The number is used up, so the next try takes the next one.
    private async Task RenumberAsync(LicenceDraft draft, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await sites.LockAsync(draft.InstallationId, ct);
        var last = await db.LicenceDrafts.Where(d => d.LicenceId == draft.LicenceId).MaxAsync(d => d.Version, ct);
        var next = LicenceFile.ReadPayload(draft.Payload)! with { Version = last + 1 };
        await db.LicenceDrafts.Where(d => d.RequestId == draft.RequestId && d.Version == draft.Version && db.Requests.Any(r => r.Id == d.RequestId && r.Status == RequestStatus.Approved))
            .ExecuteUpdateAsync(d => d.SetProperty(x => x.Version, next.Version).SetProperty(x => x.Payload, LicenceFile.Canonical(next)), ct);
        await transaction.CommitAsync(ct);
    }

    [LoggerMessage(6012, LogLevel.Information, "Request {RequestId}: licence {LicenceId} v{Version} issued")]
    private partial void LogIssued(Guid requestId, string licenceId, int version);

    [LoggerMessage(6013, LogLevel.Information, "Licence {LicenceId} revoked by {UserId}")]
    private partial void LogRevoked(string licenceId, Guid userId);

    [LoggerMessage(6046, LogLevel.Warning, "The signer did not sign the licence of request {RequestId}: {Reason}")]
    private partial void LogNotSigned(Guid requestId, StatusCode reason);

    [LoggerMessage(6047, LogLevel.Critical, "The licence of request {RequestId} signed with key {KeyId} is refused by the product's own check: {Code}")]
    private partial void LogNotVerified(Guid requestId, string keyId, string code);
}
