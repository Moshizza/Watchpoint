using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Issuance;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Renewals;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Sites;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Review;

/// <summary>Every change names the <paramref name="Revision"/> that the person saw; when it is not the current one, somebody was faster.</summary>
internal sealed record Take(int Revision);

/// <summary><paramref name="Message"/> goes to the site and is shown there.</summary>
internal sealed record Refusal(int Revision, string Message);

/// <summary><paramref name="RegisterNewKey"/> confirms that the key of the request takes the place of the registered one.</summary>
internal sealed record Approval(int Revision, IReadOnlyList<Guid> Lines, bool RegisterNewKey = false, LicenceType Type = LicenceType.HardwareBound);

/// <summary>What the reviewer would approve, to see the licence that it gives.</summary>
internal sealed record Choice(IReadOnlyList<Guid> Lines, LicenceType Type = LicenceType.HardwareBound);

internal sealed record StartedRenewal(Guid RequestId);

internal sealed record NewComment(string Text, bool Internal = false);

/// <summary>With named members, so that the database can sort by them.</summary>
internal sealed record RequestRow
{
    public required Guid Id { get; init; }

    public required RequestKind Kind { get; init; }

    public required RequestStatus Status { get; init; }

    public required DateTimeOffset ReceivedAt { get; init; }

    public required string InstallationId { get; init; }

    public required string SiteName { get; init; }

    public required Guid CustomerId { get; init; }

    public required string CustomerName { get; init; }

    /// <summary>Only for the staff.</summary>
    public required RequestWork? Work { get; init; }
}

/// <summary>Who of the team works on a request, whether one of two people approved it, and until when it should be decided.</summary>
internal sealed record RequestWork(string? AssignedTo, bool FirstApproval, DateTimeOffset? DueAt);

/// <summary>Which requests somebody wants to see. <paramref name="Open"/>: those that wait for the team; <paramref name="Mine"/>: of these, what the reader took.</summary>
internal sealed record RequestFilter(RequestStatus? Status, string? Installation, bool Open, bool Mine);

/// <summary>
/// <paramref name="Team"/> only for the staff. <paramref name="ByTeam"/>: the team started it for a renewal, with what the site sent at <paramref name="CreatedAt"/>.
/// </summary>
internal sealed record RequestView(
    RequestRow Request, int Revision, bool Uploaded, bool ByTeam, bool HasCode, string? CurrentLicenceId, RequestSite Site, IReadOnlyList<string> Nodes, RequestUsage Usage, string WatchpointVersion,
    DateTimeOffset CreatedAt, string? Text, string? Message, IReadOnlyList<CommentView> Comments, TeamView? Team);

/// <summary><paramref name="Author"/> is missing when the reader is not of the staff and the author is.</summary>
internal sealed record CommentView(DateTimeOffset At, string? Author, bool FromTeam, bool Internal, string Text);

/// <summary>What only the staff sees: who works on it, the checks, and the lines that the licence can be made of.</summary>
internal sealed record TeamView(string? AssignedTo, string? FirstApprovedBy, string? DecidedBy, IReadOnlyList<CheckView> Checks, IReadOnlyList<LineView> Lines, LicenceContent? Content, LicenceType? Type, DraftView? Licence);

/// <summary><paramref name="Taken"/>: this part of the order belongs to the installation already.</summary>
internal sealed record LineView(Guid Id, string OrderNumber, int Site, OrderItemView Item, bool Taken, bool Chosen);

/// <summary>The review of requests by the licensing team (spec LPT §6.3).</summary>
internal sealed partial class ReviewService(
    PortalDbContext db, SiteRegister sites, OrderService orders, RequestChecks checks, IOptions<PortalOptions> options, PortalMeter meter, TimeProvider time, ILogger<ReviewService> logger)
{
    private const int PageSize = 100;
    private const int LongestText = 2000;

    /// <summary>The requests a person sees, the oldest first: that is the order of the work. Whoever sent them wants the newest first.</summary>
    public async Task<IReadOnlyList<RequestRow>> RequestsAsync(Actor actor, RequestFilter filter, Guid? after, bool newest, CancellationToken ct)
    {
        var last = await Visible(actor).Where(r => r.Id == after).Select(r => (DateTimeOffset?)r.ReceivedAt).SingleOrDefaultAsync(ct);
        var (status, installation, open, mine) = filter;
        var wanted = Visible(actor).Where(r => (status == null || r.Status == status) && (installation == null || r.InstallationId == installation)
            && (!(open || mine) || RequestStates.Waiting.Contains(r.Status)) && (!mine || r.AssignedTo == actor.UserId));
        return await (newest
            ? Rows(actor, wanted.Where(r => last == null || r.ReceivedAt < last || (r.ReceivedAt == last && r.Id < after)))
                .OrderByDescending(r => r.ReceivedAt).ThenByDescending(r => r.Id)
            : Rows(actor, wanted.Where(r => last == null || r.ReceivedAt > last || (r.ReceivedAt == last && r.Id > after)))
                .OrderBy(r => r.ReceivedAt).ThenBy(r => r.Id)).Take(PageSize).ToListAsync(ct);
    }

    public async Task<Outcome<RequestView>> RequestAsync(Actor actor, Guid id, CancellationToken ct)
    {
        if (await Visible(actor).AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct) is not { } request)
        {
            return Problems.NotFound;
        }

        var row = await Rows(actor, db.Requests.Where(r => r.Id == id)).SingleAsync(ct);
        var document = SiteDocuments.Request(request.Document);
        var byTeam = request.StartedBy is not null;
        var comments = await db.RequestComments.Where(c => c.RequestId == id && (actor.IsStaff || !c.Internal)).OrderBy(c => c.At).ThenBy(c => c.Id)
            .Join(db.Users, c => c.AuthorId, u => u.Id, (c, u) => new { Comment = c, u.DisplayName, FromTeam = u.OrganisationId == null }).ToListAsync(ct);
        return new RequestView(
            row, request.Revision, request.UploadedBy is not null, byTeam, !byTeam && document.ActivationCode is not null, document.CurrentLicenceId, document.Site, [.. document.Nodes.Select(n => n.NodeId)],
            document.Usage, document.WatchpointVersion, document.CreatedAt, byTeam ? null : document.Message, request.Message,
            [.. comments.Select(c => new CommentView(c.Comment.At, actor.IsStaff || !c.FromTeam ? c.DisplayName : null, c.FromTeam, c.Comment.Internal, c.Comment.Text))],
            actor.IsStaff ? await TeamAsync(request, ct) : null);
    }

    /// <summary>
    /// Starts a renewal without a new request of the site: a request of the team with what the site sent for the licence that it has,
    /// hardware included. From here on it is a request like any other. A site whose present licence was taken back has nothing to renew.
    /// </summary>
    public async Task<Outcome<StartedRenewal>> RenewAsync(Actor actor, string installationId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await sites.LockAsync(installationId, ct) is not { } installation)
        {
            return Problems.NotFound;
        }

        if (await db.Requests.AnyAsync(r => r.InstallationId == installationId && RequestStates.Waiting.Contains(r.Status), ct))
        {
            return Problems.RequestWaiting;
        }

        var last = await (from licence in db.CurrentLicences()
                          join request in db.Requests on licence.RequestId equals request.Id
                          where licence.InstallationId == installationId
                          select request).AsNoTracking().SingleOrDefaultAsync(ct);
        if (last is null)
        {
            return Problems.NotFound;
        }

        // The random id is what a site asks for its answer with, so it must not be easier to guess than a site's own.
        var id = Guid.NewGuid();
        var now = time.GetUtcNow();
        db.Requests.Add(new LicenceRequest
        {
            Id = id,
            InstallationId = installationId,
            Kind = RequestKind.Renewal,
            Document = last.Document,
            PublicKey = last.PublicKey,
            OtherKey = !last.PublicKey.AsSpan().SequenceEqual(installation.PublicKey),
            ReceivedAt = now,
            StartedBy = actor.UserId,
            Status = RequestStatus.InReview,
            AssignedTo = actor.UserId,
        });
        db.RequestHardware.AddRange((await db.RequestHardware.AsNoTracking().Where(h => h.RequestId == last.Id).ToListAsync(ct))
            .Select(h => new RequestHardware { RequestId = id, NodeId = h.NodeId, Component = h.Component, Hash = h.Hash }));
        db.Record(now, actor.UserId, "request.renewalStarted", id, installation.CustomerId, new { installation = installationId });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        meter.Reached(RequestStatus.Submitted);
        return new StartedRenewal(id);
    }

    /// <summary>Takes a request into review, or over from somebody else.</summary>
    public Task<Outcome<None>> AssignAsync(Actor actor, Guid id, Take change, CancellationToken ct) => ChangeAsync(actor, id, change.Revision, "request.assigned", [RequestStatus.Submitted, RequestStatus.InReview], (request, _) =>
    {
        (request.Status, request.AssignedTo) = (RequestStatus.InReview, actor.UserId);
        return Task.FromResult<Problem?>(null);
    }, ct);

    /// <summary>Ends a request without a licence: rejected, or to be sent again corrected.</summary>
    public async Task<Outcome<None>> RefuseAsync(Actor actor, Guid id, Refusal change, bool correct, CancellationToken ct) => !IsText(change.Message)
        ? Problems.Invalid
        : await ChangeAsync(actor, id, change.Revision, correct ? "request.correctionAsked" : "request.rejected", [RequestStatus.InReview], (request, _) =>
        {
            (request.Status, request.Message) = (correct ? RequestStatus.NeedsCorrection : RequestStatus.Rejected, change.Message);
            Decide(request, actor);
            return Task.FromResult<Problem?>(null);
        }, ct);

    /// <summary>
    /// Approves a request with the lines of the orders that the licence is made of. Large licences need two people who choose the same
    /// lines; whoever chooses others starts again as the first. Nobody approves an order or a file that they had a hand in.
    /// </summary>
    public async Task<Outcome<RequestStatus>> ApproveAsync(Actor actor, Guid id, Approval change, CancellationToken ct)
    {
        var done = await ChangeAsync(actor, id, change.Revision, "request.approved", [RequestStatus.InReview], async (request, installation) =>
    {
        var chosen = change.Lines.ToHashSet();
        var built = await BuildAsync(request, installation, change.Lines, change.Type, ct);
        if (built.Problem is not null)
        {
            return built.Problem;
        }

        var (licence, parts) = built.Value!;
        var touched = parts.Select(p => (Guid?)p.Order.Id).ToHashSet();
        if (request.UploadedBy == actor.UserId || await db.Audit.AnyAsync(a => touched.Contains(a.SubjectId) && a.ActorId == actor.UserId, ct))
        {
            return Problems.OwnOrder;
        }

        var newKey = !request.PublicKey.AsSpan().SequenceEqual(installation.PublicKey);
        if (newKey != change.RegisterNewKey)
        {
            return Problems.KeyNotConfirmed;
        }

        var before = await db.RequestLines.Where(l => l.RequestId == id).ToListAsync(ct);
        var second = request.FirstApprovedBy is { } first && first != actor.UserId && request.LicenceType == change.Type && chosen.SetEquals(before.Select(l => l.OrderItemId))
            && await db.Users.AnyAsync(u => u.Id == first && u.DisabledAt == null && u.Roles.Any(r => Roles.Reviewers.Contains(r.Role)), ct);
        db.RequestLines.RemoveRange(before.Where(l => !chosen.Contains(l.OrderItemId)));
        db.RequestLines.AddRange(chosen.Except(before.Select(l => l.OrderItemId)).Select(line => new RequestLine { RequestId = id, OrderItemId = line }));
        request.LicenceType = change.Type;
        if (licence.Quotas.DeviceUnits > options.Value.SecondApprovalAbove && !second)
        {
            request.FirstApprovedBy = actor.UserId;
            return null;
        }

        foreach (var part in parts)
        {
            if (!await orders.BindCodeAsync(new GoodCode(part.Site.Id, part.Order.CustomerId), installation.Id, ct))
            {
                return Problems.LinesInvalid; // cancelled at this moment
            }
        }

        if (newKey)
        {
            installation.PublicKey = request.PublicKey;
            foreach (var flag in await db.Flags.Where(f => f.InstallationId == installation.Id && f.Kind == FlagKind.RequestWithOtherKey && f.ClosedAt == null).ToListAsync(ct))
            {
                (flag.ClosedAt, flag.ClosedBy) = (time.GetUtcNow(), actor.UserId);
            }

            db.Record(time.GetUtcNow(), actor.UserId, "installation.keyRegistered", id, installation.CustomerId, new { installation = installation.Id });
        }

        db.LicenceDrafts.Add(new LicenceDraft { RequestId = id, InstallationId = installation.Id, LicenceId = licence.LicenceId, Version = licence.Version, Payload = LicenceFile.Canonical(licence) });
        request.Status = RequestStatus.Approved;
        Decide(request, actor);
        return null;
    }, ct);
        return done.Problem is { } problem ? problem : await db.Requests.Where(r => r.Id == id).Select(r => r.Status).SingleAsync(ct);
    }

    /// <summary>The licence that the lines would give, next to the current one. Changes nothing.</summary>
    public async Task<Outcome<DraftView>> DraftAsync(Guid id, Choice choice, CancellationToken ct)
    {
        if (await db.Requests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct) is not { } request)
        {
            return Problems.NotFound;
        }

        if (request.Status is not (RequestStatus.Submitted or RequestStatus.InReview))
        {
            return Problems.Conflict;
        }

        var installation = await db.Installations.AsNoTracking().SingleAsync(i => i.Id == request.InstallationId, ct);
        var built = await BuildAsync(request, installation, choice.Lines, choice.Type, ct);
        return built.Problem is { } problem ? problem : DraftView.Of(built.Value.Licence, await CurrentAsync(installation.Id, null, ct), built.Value.Licence.Version > 1);
    }

    /// <summary>Adds to the thread, or for the team only a note.</summary>
    public async Task<Outcome<None>> CommentAsync(Actor actor, Guid id, NewComment comment, CancellationToken ct)
    {
        if (!IsText(comment.Text) || (comment.Internal && !actor.IsStaff))
        {
            return Problems.Invalid;
        }

        if (!actor.May(Permission.ReviewRequests) && !actor.May(Permission.CreateRequests))
        {
            return Problems.Forbidden;
        }

        if (await Visible(actor).Where(r => r.Id == id).Select(r => (Guid?)r.Id).SingleOrDefaultAsync(ct) is null)
        {
            return Problems.NotFound;
        }

        db.RequestComments.Add(new RequestComment { Id = Guid.CreateVersion7(time.GetUtcNow()), RequestId = id, AuthorId = actor.UserId, At = time.GetUtcNow(), Text = comment.Text, Internal = comment.Internal });
        await db.SaveChangesAsync(ct);
        return default(None);
    }

    // One change at a time for an installation: its key and its orders are part of a decision.
    private async Task<Outcome<None>> ChangeAsync(
        Actor actor, Guid id, int revision, string action, RequestStatus[] from, Func<LicenceRequest, Installation, Task<Problem?>> change, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await db.Requests.Where(r => r.Id == id).Select(r => r.InstallationId).SingleOrDefaultAsync(ct) is not { } installationId)
        {
            return Problems.NotFound;
        }

        var installation = (await sites.LockAsync(installationId, ct))!;
        var request = await db.Requests.SingleAsync(r => r.Id == id, ct);
        if (request.Revision != revision || !from.Contains(request.Status))
        {
            return Problems.Conflict;
        }

        if (await change(request, installation) is { } problem)
        {
            return problem;
        }

        request.Revision++;
        db.Record(time.GetUtcNow(), actor.UserId, action, id, installation.CustomerId, new { status = request.Status.ToString() });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (request.Status is RequestStatus.Approved or RequestStatus.Rejected or RequestStatus.NeedsCorrection)
        {
            meter.Decided(request.Status, time.GetUtcNow() - request.ReceivedAt);
        }

        if (request.Status is RequestStatus.Approved)
        {
            LogApproved(id, actor.UserId);
        }
        else if (request.Status is RequestStatus.Rejected or RequestStatus.NeedsCorrection)
        {
            LogRefused(id, actor.UserId);
        }

        return default(None);
    }

    private async Task<Outcome<(LicencePayload Licence, List<(Order Order, OrderSite Site)> Parts)>> BuildAsync(
        LicenceRequest request, Installation installation, IReadOnlyList<Guid> lines, LicenceType type, CancellationToken ct)
    {
        var chosen = lines.ToHashSet();
        var from = await OrdersOfAsync(installation, ct);
        var parts = from.SelectMany(o => o.Sites, (order, site) => (Order: order, Site: site)).Where(p => p.Site.Items.Any(i => chosen.Contains(i.Id))).ToList();
        var items = parts.SelectMany(p => p.Site.Items).Where(i => chosen.Contains(i.Id)).ToList();
        if (chosen.Count == 0 || chosen.Count != lines.Count || items.Count != chosen.Count || LicenceContent.From(items) is not { } content)
        {
            return Problems.LinesInvalid;
        }

        // The order with the edition says who sold the licence.
        var main = parts.Single(p => p.Site.Items.Any(i => i.Kind == ItemKind.Edition && chosen.Contains(i.Id))).Order;
        var customer = await db.Organisations.AsNoTracking().SingleAsync(o => o.Id == installation.CustomerId, ct);
        var partner = await db.Organisations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == main.PartnerId, ct);

        // Also of a licence that is approved and not signed yet: its number is taken.
        var before = await db.LicenceDrafts.Where(d => d.InstallationId == installation.Id).OrderByDescending(d => d.Version).Select(d => new { d.LicenceId, d.Version, d.Payload }).FirstOrDefaultAsync(ct);
        var document = SiteDocuments.Request(request.Document);
        var licence = LicenceBuilder.Build(
            document, content, [main, .. parts.Select(p => p.Order).Where(o => o.Id != main.Id).Distinct()], type, customer, partner,
            before is null ? null : (before.LicenceId, before.Version), time.GetUtcNow(),
            [.. await ReplacedAsync(document.CurrentLicenceId, installation.CustomerId, ct), .. before is null ? [] : Replaced(before.Payload)]);
        return licence.Problem is { } problem ? problem : (licence.Value!, parts);
    }

    /// <summary>The licence that the site says it has, when the portal gave it to this customer, and what that one replaced: an installation made anew gets another number.</summary>
    private async Task<IEnumerable<string>> ReplacedAsync(string? current, Guid customer, CancellationToken ct) =>
        await (from licence in db.Licences
               join draft in db.LicenceDrafts on licence.RequestId equals draft.RequestId
               join installation in db.Installations on licence.InstallationId equals installation.Id
               where licence.LicenceId == current && installation.CustomerId == customer
               orderby licence.Version descending
               select draft.Payload).FirstOrDefaultAsync(ct) is { } payload ? [current!, .. Replaced(payload)] : [];

    private static IEnumerable<string> Replaced(string payload) => LicenceFile.ReadPayload(payload)?.Replaces ?? [];

    /// <summary>The licence that the installation has, or had before the one of <paramref name="than"/>.</summary>
    private async Task<LicencePayload?> CurrentAsync(string installation, int? than, CancellationToken ct) =>
        await (from licence in db.Licences
               join draft in db.LicenceDrafts on licence.RequestId equals draft.RequestId
               where licence.InstallationId == installation && (than == null || licence.Version < than)
               orderby licence.Version descending
               select draft.Payload).FirstOrDefaultAsync(ct) is { } payload ? LicenceFile.ReadPayload(payload) : null;

    private void Decide(LicenceRequest request, Actor actor) => (request.DecidedAt, request.DecidedBy) = (time.GetUtcNow(), actor.UserId);

    private async Task<TeamView> TeamAsync(LicenceRequest request, CancellationToken ct)
    {
        var installation = await db.Installations.AsNoTracking().SingleAsync(i => i.Id == request.InstallationId, ct);
        var from = await OrdersOfAsync(installation, ct);
        var chosen = await db.RequestLines.Where(l => l.RequestId == request.Id).Select(l => l.OrderItemId).ToHashSetAsync(ct);
        var parts = from.SelectMany(o => o.Sites, (order, site) => (Order: order, Site: site)).ToList();

        // Until somebody chose, the checks count what the installation has.
        var counted = parts.Where(p => chosen.Count > 0 ? p.Site.Items.Any(i => chosen.Contains(i.Id)) : p.Site.InstallationId is not null).ToList();
        var items = counted.SelectMany(p => p.Site.Items).Where(i => chosen.Count == 0 || chosen.Contains(i.Id)).ToList();
        var people = new[] { request.AssignedTo, request.FirstApprovedBy, request.DecidedBy };
        var names = await db.Users.Where(u => people.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        string? Name(Guid? person) => person is { } known ? names.GetValueOrDefault(known) : null;
        return new TeamView(
            Name(request.AssignedTo), Name(request.FirstApprovedBy), Name(request.DecidedBy),
            await checks.RunAsync(request, installation, [.. counted.Select(p => p.Order).Distinct()], items, ct),
            [.. parts.SelectMany(p => p.Site.Items.OrderBy(i => i.Line), (p, i) => new LineView(
                i.Id, p.Order.Number, p.Site.Number, new OrderItemView(i.Line, i.ProductCode, i.Kind, i.Value, i.Quantity), p.Site.InstallationId is not null, chosen.Contains(i.Id)))],
            LicenceContent.From(items),
            chosen.Count > 0 ? request.LicenceType : null,
            await db.LicenceDrafts.Where(d => d.RequestId == request.Id).Select(d => d.Payload).SingleOrDefaultAsync(ct) is { } payload && LicenceFile.ReadPayload(payload) is { } licence
                ? DraftView.Of(licence, await CurrentAsync(installation.Id, licence.Version, ct), hasNumber: true)
                : null);
    }

    /// <summary>The orders of the customer with the parts that this installation has or can still have.</summary>
    private async Task<List<Order>> OrdersOfAsync(Installation installation, CancellationToken ct) =>
        [.. (await db.Orders.AsNoTracking().Where(o => o.CustomerId == installation.CustomerId && o.CancelledAt == null)
            .Include(o => o.Sites.Where(s => s.InstallationId == null || s.InstallationId == installation.Id)).ThenInclude(s => s.Items)
            .OrderBy(o => o.Id).ToListAsync(ct)).Where(o => o.Sites.Count > 0)];

    private IQueryable<LicenceRequest> Visible(Actor actor) =>
        db.Requests.Where(r => db.Installations.Any(i => i.Id == r.InstallationId && db.OrganisationsOf(actor).Any(o => o.Id == i.CustomerId)));

    private IQueryable<RequestRow> Rows(Actor actor, IQueryable<LicenceRequest> requests) => Rows(requests, actor.IsStaff, options.Value.ReviewWithinHours);

    private IQueryable<RequestRow> Rows(IQueryable<LicenceRequest> requests, bool staff, int hours) =>
        from request in requests
        join installation in db.Installations on request.InstallationId equals installation.Id
        join customer in db.Organisations on installation.CustomerId equals customer.Id
        select new RequestRow
        {
            Id = request.Id,
            Kind = request.Kind,
            Status = request.Status,
            ReceivedAt = request.ReceivedAt,
            InstallationId = installation.Id,
            SiteName = installation.Name,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            Work = !staff ? null : new RequestWork(
                db.Users.Where(u => u.Id == request.AssignedTo).Select(u => u.DisplayName).FirstOrDefault(),
                request.FirstApprovedBy != null,
                request.Status == RequestStatus.Submitted || request.Status == RequestStatus.InReview ? request.ReceivedAt.AddHours(hours) : null),
        };

    private static bool IsText(string text) => !string.IsNullOrWhiteSpace(text) && text.Length <= LongestText && text.All(c => !char.IsControl(c) || c is '\n' or '\r' or '\t');

    [LoggerMessage(6010, LogLevel.Information, "Request {RequestId} approved by {UserId}")]
    private partial void LogApproved(Guid requestId, Guid userId);

    [LoggerMessage(6011, LogLevel.Information, "Request {RequestId} rejected or returned by {UserId}")]
    private partial void LogRefused(Guid requestId, Guid userId);
}
