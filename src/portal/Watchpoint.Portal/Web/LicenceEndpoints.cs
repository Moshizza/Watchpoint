using System.Text;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Issuance;
using Watchpoint.Portal.Push;

namespace Watchpoint.Portal.Web;

internal static class LicenceEndpoints
{
    public static void MapLicences(this IEndpointRouteBuilder routes)
    {
        var api = routes.MapGroup("/api/v1");
        api.MapPost("requests/{id:guid}/issue", async (Guid id, Actor actor, IssueService issue, CancellationToken ct) =>
            (await issue.IssueAsync(actor, id, ct)).ToResult()).Needs(Permission.IssueLicences).AnswersNothing("issueLicence");
        api.MapGet("licences", (string? installation, string? after, int? version, bool? newest, Actor actor, IssueService issue, CancellationToken ct) =>
            issue.LicencesAsync(actor, installation, after, version, newest ?? false, ct)).Needs(Permission.ReadLicences).Answers<IReadOnlyList<LicenceRow>>("listLicences");
        api.MapGet("licences/{id}/{version:int}/file", async (string id, int version, Actor actor, IssueService issue, CancellationToken ct) =>
            (await issue.DocumentAsync(actor, id, version, ct)).ToResult(document => Results.File(Encoding.UTF8.GetBytes(document), "application/octet-stream", $"{id}-v{version}.wplic")))
            .Needs(Permission.ReadLicences);
        api.MapPost("installations/{id}/push-code", async (string id, Actor actor, PushCodes codes, CancellationToken ct) =>
            (await codes.CreateAsync(actor, id, ct)).ToResult()).Needs(Permission.ReadLicences).Answers<PushCode>("createPushCode");
        api.MapPost("licences/{id}/revoke", async (string id, Revocation revocation, Actor actor, IssueService issue, CancellationToken ct) =>
            (await issue.RevokeAsync(actor, id, revocation, ct)).ToResult()).Needs(Permission.IssueLicences).AnswersNothing("revokeLicence");
    }
}
