using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Internal.Privacy;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Events.Contracts;

/// <summary>REST endpoints for the personal data in the history (spec HIS §12).</summary>
public static class PrivacyEndpoints
{
    /// <summary>The permission of every privacy request.</summary>
    public const string Permission = "admin.privacy";

    /// <summary>The longest reference of a person.</summary>
    public const int MaxReferenceLength = 200;

    /// <summary>The longest reason.</summary>
    public const int MaxReasonLength = 1000;

    /// <summary>Maps <c>/api/v1/privacy</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapPrivacyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var g = endpoints.MapGroup("/api/v1/privacy").WithTags("Privacy");
        g.MapPost("/search", (SubjectBody? body, HttpContext http, [FromServices] SubjectRequests requests) =>
            Reference(body?.PersonRef) is { } error ? HttpResults.Problem(error) : ApiResults.Accepted(requests.StartSearch(http.CurrentUser().UserId, body!.PersonRef!)))
            .RequirePermission(Permission).Heavy().AnswersJob().WithName("Privacy_Search").WithSummary("Find what the history holds about a person (job)");
        g.MapPost("/export", (SubjectBody? body, HttpContext http, [FromServices] SubjectRequests requests) =>
            Reference(body?.PersonRef) is { } error ? HttpResults.Problem(error) : ApiResults.Accepted(requests.StartExport(http.CurrentUser().UserId, body!.PersonRef!)))
            .RequirePermission(Permission).Heavy().AnswersJob().WithName("Privacy_Export").WithSummary("Export what the history holds about a person (job)");
        g.MapGet("/export/{jobId:guid}/file", (Guid jobId, HttpContext http, [FromServices] SubjectRequests requests) =>
            requests.Open(jobId, http.CurrentUser().UserId) is { } file
                ? Results.File(file.Stream, file.ContentType, file.Name)
                : HttpResults.Problem(EventErrors.NotFound(jobId)))
            .RequirePermission(Permission).WithName("Privacy_ExportFile").WithSummary("Download the export of a person");
        g.MapPost("/erase", EraseAsync).RequirePermission(Permission).Heavy().AnswersJob().WithName("Privacy_Erase").WithSummary("Erase a person from the history (job)");
        g.MapPost("/purge/preview", (HttpContext http, [FromServices] SubjectRequests requests) => ApiResults.Accepted(requests.StartPreview(http.CurrentUser().UserId)))
            .RequirePermission(Permission).Heavy().AnswersJob().WithName("Privacy_PreviewPurge").WithSummary("Count what the next purge removes (job)");
        return endpoints;
    }

    internal sealed record SubjectBody(string? PersonRef);

    internal sealed record EraseBody(string? PersonRef, string? Reason, string? StepUpToken);

    private static async Task<IResult> EraseAsync(
        EraseBody? body, HttpContext http, [FromServices] SubjectRequests requests, [FromServices] ErasureProof proofs)
    {
        if (Reference(body?.PersonRef) is { } error)
        {
            return HttpResults.Problem(error);
        }

        if (string.IsNullOrWhiteSpace(body!.Reason))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/reason")]));
        }

        if (body.Reason.Length > MaxReasonLength)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/reason", $"text of at most {MaxReasonLength} characters")]));
        }

        if (requests.WhyNoErase() is { } refused)
        {
            return HttpResults.Problem(refused);
        }

        // Last, so that a mistake in the form does not cost the proof.
        var user = http.CurrentUser();
        var proof = proofs.Consume(body.StepUpToken, user.SessionId);
        if (!proof.IsSuccess)
        {
            return HttpResults.Problem(proof.Error);
        }

        return ApiResults.Accepted(await requests.StartEraseAsync(user.UserId, body.PersonRef!, body.Reason, http.RequestAborted).ConfigureAwait(false));
    }

    /// <summary>What is wrong with a reference; null when it can be looked for. A pseudonym stands for nobody any more.</summary>
    private static Error? Reference(string? text) =>
        string.IsNullOrWhiteSpace(text) ? CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/personRef")])
        : text.Length > MaxReferenceLength || text.StartsWith(HistoryPersonReferences.PseudonymPrefix, StringComparison.Ordinal)
            ? CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/personRef", "reference")])
            : null;
}
