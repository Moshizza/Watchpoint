using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Pairing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Federation;

/// <summary>REST endpoints of the links to other sites (spec FED §11).</summary>
public static class FederationEndpoints
{
    private const string View = "config.federation.view";
    private const string Edit = "config.federation.edit";

    /// <summary>Maps <c>/federation</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapFederationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var api = endpoints.MapGroup("/api/v1/federation").WithTags("Federation");

        api.MapGet("/links", ([FromServices] IFederationLinks links) => ApiResults.Items(links.All.Select(LinkDto.Of)))
            .RequirePermission(View).Produces<ItemsDto<LinkDto>>().WithName("Federation_ListLinks").WithSummary("The links to other sites");

        api.MapGet("/links/{id:guid}", (Guid id, [FromServices] LinkStore links) =>
            links.Find(FederationLinkId.From(id)) is { Link: var link } ? HttpResults.Versioned(LinkDto.Of(link), link.Version) : HttpResults.Problem(FedErrors.LinkNotFound(FederationLinkId.From(id))))
            .RequirePermission(View).Produces<LinkDto>().WithName("Federation_GetLink").WithSummary("A link to another site");

        api.MapGet("/connections", async ([FromServices] IFederationConnections connections, CancellationToken ct) =>
                ApiResults.Items((await connections.ReadAsync(ct).ConfigureAwait(false)).Select(ConnectionDto.Of)))
            .RequirePermission(View).Produces<ItemsDto<ConnectionDto>>().WithName("Federation_ListConnections").WithSummary("Whether the two sites of each link are connected");

        api.MapPatch("/links/{id:guid}", async (Guid id, LinkBody body, HttpContext http, [FromServices] LinkService service) => Versioned(
                await service.UpdateAsync(FederationLinkId.From(id), body.Name, body.Addresses, http.ExpectedVersion() ?? -1, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false)))
            .RequirePermission(Edit).ConfigurationEndpoint().Versioned().Produces<LinkDto>().WithName("Federation_UpdateLink").WithSummary("Change the name of a link, or where the other site is dialled");

        api.MapPut("/links/{id:guid}/filter", async (Guid id, FilterBody body, HttpContext http, [FromServices] LinkService service) => Versioned(body.Filter is null
                ? CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/filter")])
                : await service.SetFilterAsync(FederationLinkId.From(id), body.Filter, http.ExpectedVersion() ?? -1, () => StepUp(http, body.StepUpToken, out var error) ? Result.Success() : error,
                    http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false)))
            .RequirePermission(Edit).ConfigurationEndpoint().Versioned().Produces<LinkDto>().WithName("Federation_SetFilter")
            .WithSummary("Choose what this site sends to its central site; a step-up proof is needed when more is sent than before");

        api.MapPost("/invitations", async (InviteBody body, HttpContext http, [FromServices] LinkService service) =>
        {
            if (!ToRole(body.Role).TryGetValue(out var role, out var error) || !StepUp(http, body.StepUpToken, out error))
            {
                return HttpResults.Problem(error);
            }

            http.Response.Headers.CacheControl = "no-store";
            return HttpResults.From(await service.InviteAsync(body.Name, role, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                c => Results.Json(new InvitationDto(c.Text, LinkDto.Of(c.Link)), ApiJson.Options, statusCode: StatusCodes.Status201Created));
        }).RequirePermission(Edit).ConfigurationEndpoint().Produces<InvitationDto>(StatusCodes.Status201Created).WithName("Federation_Invite")
            .WithSummary("Invite another site to a link: the invitation is shown once and is valid 24 hours");

        api.MapPost("/invitations/read", (ReadBody body, HttpContext http, [FromServices] LinkService service) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return HttpResults.From(service.Read(body.Invitation), i => ApiResults.Ok(InvitationContentDto.Of(i)));
        }).RequirePermission(Edit).ConfigurationEndpoint().Produces<InvitationContentDto>().WithName("Federation_ReadInvitation")
            .WithSummary("What an invitation of another site says, to compare its fingerprint before it is accepted");

        api.MapPost("/links/accept", async (AcceptBody body, HttpContext http, [FromServices] LinkService service) => StepUp(http, body.StepUpToken, out var error)
                ? HttpResults.From(await service.AcceptAsync(body.Invitation, body.Name, body.Fingerprint, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                    l => HttpResults.CreatedVersioned("/api/v1/federation/links/" + l.Id.Value, LinkDto.Of(l), l.Version))
                : HttpResults.Problem(error))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<LinkDto>(StatusCodes.Status201Created).WithName("Federation_Accept")
            .WithSummary("Accept the invitation of another site: the two sites are paired");

        api.MapPost("/links/{id:guid}/confirm", async (Guid id, ConfirmBody body, HttpContext http, [FromServices] LinkService service) => StepUp(http, body.StepUpToken, out var error)
                ? Versioned(await service.ConfirmAsync(FederationLinkId.From(id), body.Fingerprint, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false))
                : HttpResults.Problem(error))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<LinkDto>().WithName("Federation_Confirm")
            .WithSummary("Confirm the site that used an invitation of this one");

        api.MapPost("/links/{id:guid}/withdraw", async (Guid id, WithdrawBody body, HttpContext http, [FromServices] LinkService service) => Versioned(
                await service.WithdrawAsync(FederationLinkId.From(id), http.CurrentUser().UserId, () => StepUp(http, body.StepUpToken, out var error) ? Result.Success() : error, http.RequestAborted)
                    .ConfigureAwait(false)))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<LinkDto>().WithName("Federation_Withdraw")
            .WithSummary("Ask the central site to delete all personal data it has from this one; none may be sent any more");

        api.MapPost("/links/{id:guid}/suspend", async (Guid id, HttpContext http, [FromServices] LinkService service) =>
                Versioned(await service.SuspendAsync(FederationLinkId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false)))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<LinkDto>().WithName("Federation_Suspend").WithSummary("Switch a link off for a while");

        api.MapPost("/links/{id:guid}/resume", async (Guid id, HttpContext http, [FromServices] LinkService service) =>
                Versioned(await service.ResumeAsync(FederationLinkId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false)))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<LinkDto>().WithName("Federation_Resume").WithSummary("Switch a suspended link on again");

        api.MapPost("/links/{id:guid}/revoke", async (Guid id, HttpContext http, [FromServices] LinkService service) =>
                Versioned(await service.RevokeAsync(FederationLinkId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false)))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces<LinkDto>().WithName("Federation_Revoke")
            .WithSummary("End a link for good: the other site is not trusted any more");

        api.MapDelete("/links/{id:guid}", async (Guid id, HttpContext http, [FromServices] LinkService service) =>
                HttpResults.From(await service.DeleteAsync(FederationLinkId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false)))
            .RequirePermission(Edit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Federation_DeleteLink")
            .WithSummary("Take back an open invitation, or remove a revoked link");

        return endpoints;
    }

    private static IResult Versioned(Result<FederationLink> result) => HttpResults.From(result, l => HttpResults.Versioned(LinkDto.Of(l), l.Version));

    private static bool StepUp(HttpContext http, string? token, out Error error)
    {
        var proof = ((FederationStepUp)http.RequestServices.GetService(typeof(FederationStepUp))!).Proofs.Consume(token, http.CurrentUser().SessionId);
        error = proof.IsSuccess ? null! : proof.Error;
        return proof.IsSuccess;
    }

    private static Result<FederationRole> ToRole(string? role) => role switch
    {
        "child" => FederationRole.Child,
        "central" => FederationRole.Central,
        _ => CommonErrors.ValidationFailed([CommonErrors.NotAllowedAt("/role", ["child", "central"])]),
    };

    private static string Camel<T>(T value)
        where T : struct, Enum => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    internal sealed record PeerDto(Guid SiteId, string Name, string CaFingerprint);

    internal sealed record LinkDto(
        Guid Id, string Name, string Role, string Status, bool Dials, IReadOnlyList<string> Addresses, PeerDto? Peer, Guid? IdentityUserId, DateTimeOffset? InvitationExpiresAt,
        DateTimeOffset CreatedAt, DateTimeOffset? PairedAt, DateTimeOffset? RevokedAt, FederationFilter? Filter, long Version)
    {
        public static LinkDto Of(FederationLink l) => new(
            l.Id.Value, l.Name, Camel(l.Role), Camel(l.Status), l.Dials, l.Addresses, l.Peer is { } p ? new PeerDto(p.Site.Value, p.Name, p.CaFingerprint) : null, l.Identity?.Value,
            l.Status == FederationLinkStatus.Invited ? l.InvitationExpiresAt : null, l.CreatedAt, l.PairedAt, l.RevokedAt, l.Filter, l.Version);
    }

    /// <param name="LinkId">The link.</param>
    /// <param name="Connected">Whether the two sites are connected.</param>
    /// <param name="Since">Since when.</param>
    /// <param name="Reason">The error code of why they are not.</param>
    /// <param name="Node">The node that has the connection, or tried last.</param>
    /// <param name="PeerVersion">The product version of the other site.</param>
    /// <param name="ClockDifferenceSeconds">How far the clock of the other site is ahead of this one.</param>
    /// <param name="OpenErasures">How many erases the central site has not confirmed yet.</param>
    internal sealed record ConnectionDto(Guid LinkId, bool Connected, DateTimeOffset Since, string? Reason, string Node, string? PeerVersion, double? ClockDifferenceSeconds, int OpenErasures)
    {
        public static ConnectionDto Of(FederationConnection c) => new(c.Link.Value, c.Connected, c.Since, c.Reason, c.Node, c.PeerVersion, c.ClockDifference?.TotalSeconds, c.OpenErasures);
    }

    /// <param name="Invitation">The text for the other site; it cannot be read again.</param>
    /// <param name="Link">The link that waits for it.</param>
    internal sealed record InvitationDto(string Invitation, LinkDto Link);

    /// <summary>An invitation as shown before it is accepted; the role is what this site becomes.</summary>
    internal sealed record InvitationContentDto(Guid LinkId, Guid SiteId, string SiteName, string CaFingerprint, string Role, IReadOnlyList<string> Addresses, DateTimeOffset ExpiresAt)
    {
        public static InvitationContentDto Of(Invitation i) =>
            new(i.Link.Value, i.Site.Value, i.SiteName, LinkTrust.Fingerprint(i.Ca), Camel(i.Role), i.Addresses, i.ExpiresAt);
    }

    private sealed record LinkBody(string? Name, IReadOnlyList<string>? Addresses);

    /// <summary>The role is what this site becomes: <c>child</c> or <c>central</c>.</summary>
    private sealed record InviteBody(string? Name, string? Role, string? StepUpToken);

    private sealed record ReadBody(string? Invitation);

    private sealed record AcceptBody(string? Invitation, string? Name, string? Fingerprint, string? StepUpToken);

    /// <param name="Filter">What is sent.</param>
    /// <param name="StepUpToken">Needed when more is sent than before.</param>
    private sealed record FilterBody(FederationFilter? Filter, string? StepUpToken);

    private sealed record WithdrawBody(string? StepUpToken);

    private sealed record ConfirmBody(string? Fingerprint, string? StepUpToken);
}
