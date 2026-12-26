using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Issuance;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Review;
using Watchpoint.Portal.Sites;

namespace Watchpoint.Portal.Web;

internal static class ReviewEndpoints
{
    public static void MapReview(this IEndpointRouteBuilder routes)
    {
        var api = routes.MapGroup("/api/v1");
        api.MapGet("requests", async (string? status, string? installation, bool? open, bool? mine, Guid? after, bool? newest, Actor actor, ReviewService review, CancellationToken ct) =>
            QueryName.TryRead<RequestStatus>(status, out var wanted)
                ? Results.Ok(await review.RequestsAsync(actor, new RequestFilter(wanted, installation, open ?? false, mine ?? false), after, newest ?? false, ct))
                : Problems.Invalid.ToResult()).Needs(Permission.ReadRequests).Answers<IReadOnlyList<RequestRow>>("listRequests");
        api.MapGet("requests/{id:guid}/review", async (Guid id, Actor actor, ReviewService review, CancellationToken ct) =>
            (await review.RequestAsync(actor, id, ct)).ToResult()).Needs(Permission.ReadRequests).Answers<RequestView>("getRequest");
        api.MapPost("requests/{id:guid}/comments", async (Guid id, NewComment comment, Actor actor, ReviewService review, CancellationToken ct) =>
            (await review.CommentAsync(actor, id, comment, ct)).ToResult()).Needs(Permission.ReadRequests).AnswersNothing("addComment");
        api.MapPost("requests/{id:guid}/assign", async (Guid id, Take change, Actor actor, ReviewService review, CancellationToken ct) =>
            (await review.AssignAsync(actor, id, change, ct)).ToResult()).Needs(Permission.ReviewRequests).AnswersNothing("takeRequest");
        api.MapPost("requests/{id:guid}/approve", async (Guid id, Approval change, Actor actor, ReviewService review, IssueService issue, CancellationToken ct) =>
        {
            // The decision counts also when the signer is away: the request stays approved, and somebody tries again.
            var approved = await review.ApproveAsync(actor, id, change, ct);
            if (approved is { Problem: null, Value: RequestStatus.Approved })
            {
                await issue.IssueAsync(actor, id, ct);
            }

            return approved.ToResult(_ => Results.NoContent());
        }).Needs(Permission.ReviewRequests).AnswersNothing("approveRequest");
        api.MapPost("requests/{id:guid}/draft", async (Guid id, Choice choice, Actor actor, ReviewService review, CancellationToken ct) =>
            (await review.DraftAsync(id, choice, ct)).ToResult()).Needs(Permission.ReviewRequests).Answers<DraftView>("draftLicence");
        api.MapPost("requests/{id:guid}/reject", async (Guid id, Refusal change, Actor actor, ReviewService review, CancellationToken ct) =>
            (await review.RefuseAsync(actor, id, change, correct: false, ct)).ToResult()).Needs(Permission.ReviewRequests).AnswersNothing("rejectRequest");
        api.MapPost("requests/{id:guid}/correction", async (Guid id, Refusal change, Actor actor, ReviewService review, CancellationToken ct) =>
            (await review.RefuseAsync(actor, id, change, correct: true, ct)).ToResult()).Needs(Permission.ReviewRequests).AnswersNothing("askCorrection");

        api.MapGet("installations", (string? after, Actor actor, SiteService sites, CancellationToken ct) => sites.InstallationsAsync(actor, after, ct))
            .Needs(Permission.ReadSites).Answers<IReadOnlyList<InstallationView>>("listInstallations");
        api.MapGet("installations/{id}", async (string id, Actor actor, SiteService sites, CancellationToken ct) =>
            (await sites.InstallationAsync(actor, id, ct)).ToResult()).Needs(Permission.ReadSites).Answers<InstallationView>("getInstallation");
        api.MapPut("installations/{id}/duplicate", async (string id, DuplicateDecision decision, Actor actor, SiteService sites, CancellationToken ct) =>
            (await sites.SetDuplicateAsync(actor, id, decision, ct)).ToResult()).Needs(Permission.ReviewRequests).AnswersNothing("setDuplicate");
        api.MapPost("installations/{id}/renewal", async (string id, Actor actor, ReviewService review, CancellationToken ct) =>
            (await review.RenewAsync(actor, id, ct)).ToResult()).Needs(Permission.ReviewRequests).Answers<StartedRenewal>("startRenewal");
        api.MapGet("flags", (SiteService sites, CancellationToken ct) => sites.FlagsAsync(ct)).Needs(Permission.ReviewRequests).Answers<IReadOnlyList<FlagView>>("listFlags");
        api.MapPost("flags/{id:guid}/close", async (Guid id, FlagClosing closing, Actor actor, SiteService sites, CancellationToken ct) =>
            (await sites.CloseFlagAsync(actor, id, closing, ct)).ToResult()).Needs(Permission.ReviewRequests).AnswersNothing("closeFlag");
    }
}
