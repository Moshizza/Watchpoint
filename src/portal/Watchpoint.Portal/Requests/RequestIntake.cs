using Microsoft.EntityFrameworkCore;
using Npgsql;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Review;
using Watchpoint.Portal.Sites;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Requests;

internal sealed record RequestReceipt(Guid RequestId, RequestStatus Status);

/// <summary>All that whoever knows the id of a request learns of it.</summary>
internal sealed record RequestAnswer(RequestStatus Status, string? Licence = null, string? Message = null);

/// <summary>Takes the requests of sites, sent by themselves or uploaded by a person (spec LPT §6.1).</summary>
internal sealed partial class RequestIntake(PortalDbContext db, OrderService orders, SiteRegister sites, PortalMeter meter, TimeProvider time, ILogger<RequestIntake> logger)
{
    private const int MostOpen = 5;
    private const int MostInADay = 10;
    private static readonly RequestStatus[] _open = [RequestStatus.Submitted, RequestStatus.InReview, RequestStatus.Approved];

    /// <summary>
    /// Stores a request. A site that did not get the answer sends the same again and gets the same answer. Whatever is wrong with the
    /// code, the installation or the customer is one refusal without a reason: it would tell strangers what others have.
    /// </summary>
    public async Task<Outcome<RequestReceipt>> SubmitAsync(string file, Actor? uploader, CancellationToken ct)
    {
        if (SiteDocuments.ReadRequest(file) is not var (request, signed))
        {
            return Problems.RequestInvalid;
        }

        var (key, id) = (signed.PublicKey.ToArray(), request.Site.InstallationId);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var installation = await sites.LockAsync(id, ct);
        var known = await db.Requests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == request.RequestId, ct);

        // Every question is asked whatever the earlier answers were, so that the time does not tell which one was wrong.
        var code = await orders.FindCodeAsync(request.ActivationCode, id, ct);
        var customer = installation?.CustomerId ?? code?.CustomerId;
        var visible = uploader is null || await db.OrganisationsOf(uploader).AnyAsync(o => o.Id == customer, ct);
        if (known is not null)
        {
            return visible && known.Document == signed.Document && known.PublicKey.AsSpan().SequenceEqual(key)
                ? new RequestReceipt(known.Id, known.Status)
                : Problems.RequestRefused;
        }

        if (customer is null || !visible
            || (request.ActivationCode is null ? request.Kind == RequestKind.Activation : code is null || code.CustomerId != customer))
        {
            return Problems.RequestRefused;
        }

        // Requests with another key have a limit of their own: nobody can use up the one of a site whose id became known.
        var (now, otherKey) = (time.GetUtcNow(), installation is not null && !installation.PublicKey.AsSpan().SequenceEqual(key));
        var before = db.Requests.Where(r => r.InstallationId == id && r.OtherKey == otherKey);
        if (await before.CountAsync(r => _open.Contains(r.Status), ct) >= MostOpen
            || await before.CountAsync(r => r.ReceivedAt > now.AddDays(-1), ct) >= MostInADay)
        {
            return Problems.TooManyRequests;
        }

        if (code is not null && !await orders.BindCodeAsync(code, id, ct))
        {
            return Problems.RequestRefused;
        }

        if (installation is null)
        {
            db.Installations.Add(new Installation { Id = id, CustomerId = customer.Value, Name = request.Site.Name, Country = request.Site.Country, PublicKey = key, FirstSeenAt = now });
        }
        else if (otherKey)
        {
            await sites.FlagAsync(id, FlagKind.RequestWithOtherKey, new { request.RequestId, sameHardware = await IsSameHardwareAsync(request, installation, ct) }, ct);
        }
        else
        {
            (installation.Name, installation.Country) = (request.Site.Name, request.Site.Country);
        }

        db.Requests.Add(new LicenceRequest
        {
            Id = request.RequestId,
            InstallationId = id,
            Kind = request.Kind,
            OrderSiteId = code?.OrderSiteId,
            Document = signed.Document,
            PublicKey = key,
            OtherKey = otherKey,
            ReceivedAt = now,
            UploadedBy = uploader?.UserId,
        });
        db.RequestHardware.AddRange(request.Nodes.SelectMany(node => node.Footprint.Components.Where(c => c.Value is not null)
            .Select(c => new RequestHardware { RequestId = request.RequestId, NodeId = node.NodeId, Component = c.Key, Hash = c.Value! })));
        db.Record(now, uploader?.UserId, "request.received", request.RequestId, customer, new { kind = request.Kind.ToString(), otherKey });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problems.RequestRefused; // the same id for two installations at the same moment
        }

        await transaction.CommitAsync(ct);
        meter.Reached(RequestStatus.Submitted);
        LogReceived(request.RequestId, request.Kind, uploader is null ? "site" : "upload");
        return new RequestReceipt(request.RequestId, RequestStatus.Submitted);
    }

    /// <summary>What a site asks for every quarter of an hour. The random id is all it needs: the licence is good for that site only.</summary>
    public async Task<Outcome<RequestAnswer>> AnswerAsync(Guid id, CancellationToken ct)
    {
        if (await db.Requests.AsNoTracking().Where(r => r.Id == id).Select(r => new { r.Status, r.Message }).SingleOrDefaultAsync(ct) is not { } request)
        {
            return Problems.NotFound;
        }

        return request.Status switch
        {
            RequestStatus.Issued => new RequestAnswer(request.Status, Licence: await db.Licences.Where(l => l.RequestId == id && l.RevokedAt == null).OrderByDescending(l => l.Version).Select(l => l.Document).FirstOrDefaultAsync(ct)),
            RequestStatus.Rejected or RequestStatus.NeedsCorrection => new RequestAnswer(request.Status, Message: request.Message),
            _ => new RequestAnswer(request.Status),
        };
    }

    // Against the last request with the registered key: every node of the new one must be one of the old.
    private async Task<bool> IsSameHardwareAsync(LicenceRequestDocument request, Installation installation, CancellationToken ct)
    {
        var last = await db.Requests.Where(r => r.InstallationId == installation.Id && r.PublicKey == installation.PublicKey)
            .OrderByDescending(r => r.ReceivedAt).Select(r => r.Document).FirstOrDefaultAsync(ct);
        return last is not null && SiteDocuments.Request(last).Nodes is var nodes
            && request.Nodes.All(node => nodes.Any(old => FootprintMatcher.Match(old.Footprint, node.Footprint).IsMatch));
    }

    [LoggerMessage(6000, LogLevel.Information, "Request {RequestId} ({Kind}) received by {Channel}")]
    private partial void LogReceived(Guid requestId, RequestKind kind, string channel);
}
