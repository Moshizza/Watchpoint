using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing;

/// <summary>The import of a licence: the text of the <c>.wplic</c> file and a step-up proof.</summary>
public sealed record ImportLicenceBody(string? Licence, string? StepUpToken);

/// <summary>One issue of the licence status.</summary>
public sealed record LicenceIssueDto(LicenceIssueKind Kind, DateTimeOffset Since, DateTimeOffset? GraceUntil, IReadOnlyDictionary<string, object?>? Details);

/// <summary>The licence status; everyone signed in sees the state and its issues, the rest needs <c>config.licence</c>.</summary>
public sealed record LicenceStatusDto(LicenceState State, IReadOnlyList<LicenceIssueDto> Issues, DateTimeOffset EvaluatedAt,
    LicenceSummary? Licence, Usage? Usage);

/// <summary>The hashed footprint of this node and how many components match each licensed node.</summary>
public sealed record NodeFootprintDto(IReadOnlyDictionary<string, string?> Components, IReadOnlyList<NodeFootprintMatch> Matches);

/// <summary>One accepted licence.</summary>
public sealed record AcceptedLicenceDto(Guid Id, string LicenceId, int Version, DateTimeOffset ImportedAt, Guid? ImportedBy, bool Current);

/// <summary>The REST endpoints of licensing (spec LIC §11).</summary>
public static class LicensingEndpoints
{
    private const string Permission = "config.licence";

    // The file, escaped inside a JSON body.
    private const long MaxImportBytes = 1024 * 1024;

    /// <summary>Maps <c>/api/v1/licensing</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns><paramref name="endpoints"/>.</returns>
    public static IEndpointRouteBuilder MapLicensingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup("/api/v1/licensing").WithTags("Licensing");

        group.MapGet("status", StatusAsync).RequireAuthentication().WithName("Licensing_Status")
            .WithSummary("Licence state; details with config.licence").Produces<LicenceStatusDto>();

        group.MapGet("footprints", ([FromServices] IFootprintCollector collector, [FromServices] ILicenceGate gate) =>
            HttpResults.From(collector.Collect(), footprint => ApiResults.Ok(new NodeFootprintDto(
                footprint.Components.ToDictionary(c => c.Key.ToString().ToLowerInvariant(), c => (string?)c.Value), gate.Status.Licence?.NodeMatches ?? []))))
            .RequirePermission(Permission).ConfigurationEndpoint().WithName("Licensing_Footprints").Produces<NodeFootprintDto>();

        group.MapGet("licences", async (HttpContext http, [FromServices] IDbContextFactory<LicensingDbContext> factory) =>
        {
            await using var db = await factory.CreateDbContextAsync(http.RequestAborted).ConfigureAwait(false);
            var rows = await db.Licences.Select(l => new AcceptedLicenceDto(l.Id, l.LicenceId, l.Version, l.ImportedAt, l.ImportedBy, l.Current))
                .ToListAsync(http.RequestAborted).ConfigureAwait(false);
            return ApiResults.Ok(new { items = rows.OrderByDescending(l => l.ImportedAt).ToList() });
        }).RequirePermission(Permission).ConfigurationEndpoint().WithName("Licensing_Licences").WithSummary("Licence history");

        group.MapPost("licence", async (ImportLicenceBody body, HttpContext http, [FromServices] LicenceImporter importer,
            [FromServices] ILicenceStepUp stepUp) =>
        {
            var user = http.CurrentUser();
            if (string.IsNullOrWhiteSpace(body.Licence))
            {
                return HttpResults.Problem(Error.Create(ErrorKind.Validation, LicensingErrors.InvalidSignature, ("reason", "empty")));
            }

            // After the form, so that a mistake there does not cost the proof.
            var proof = stepUp.Consume(body.StepUpToken, user.SessionId);
            if (!proof.IsSuccess)
            {
                return HttpResults.Problem(proof.Error);
            }

            var result = await importer.ImportAsync(body.Licence, user.UserId, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(result, imported => ApiResults.Ok(imported));
        }).RequirePermission(Permission).ConfigurationEndpoint().WithMetadata(new RequestSizeLimitAttribute(MaxImportBytes))
            .WithName("Licensing_Import").WithSummary("Import a licence (step-up)");

        return endpoints;
    }

    private static async Task<IResult> StatusAsync(HttpContext http, [FromServices] ILicenceGate gate)
    {
        // What the licence says about the site is configuration: only its desktop client gets it.
        var user = http.CurrentUser();
        var details = user.ClientKind == ClientKind.Desktop
            && await user.HasPermissionAsync(PermissionCode.FromTrusted(Permission), http.RequestAborted).ConfigureAwait(false);
        var status = gate.Status;
        return ApiResults.Ok(new LicenceStatusDto(
            status.State,
            [.. status.Issues.Select(i => new LicenceIssueDto(i.Kind, i.Since, i.GraceUntil, details ? i.Details : null))],
            status.EvaluatedAt,
            details ? status.Licence : null,
            details ? status.Usage : null));
    }
}
