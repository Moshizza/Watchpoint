using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Internal.Hooks;

namespace Watchpoint.Scripting.Contracts;

/// <summary>The HTTP endpoints of scripting (spec SCR §13). The documents are edited through the drafts of the configuration.</summary>
public static class ScriptEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="endpoints">The endpoint routes.</param>
    /// <returns>The endpoint routes.</returns>
    public static IEndpointRouteBuilder MapScriptEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var scripts = endpoints.MapGroup("/api/v1/scripts").WithTags("Scripts");
        scripts.MapPost("/{id:guid}/hooks/{name}/secret", MakeSecretAsync).RequirePermission("config.scripts.edit").ConfigurationEndpoint().Produces<ScriptHookSecretDto>().WithName("Scripts_MakeHookSecret")
            .WithSummary("Make the secret of a webhook of a script, shown once; an older one counts no more");
        scripts.MapPost("/hooks/{key}/{name}", TakeAsync).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(ScriptHooks.MaxBody)).Produces(StatusCodes.Status200OK).Produces(StatusCodes.Status204NoContent)
            .WithName("Scripts_Hook").WithSummary("Start a script from another system (signature validated); the script gives the answer");
        return endpoints;
    }

    /// <summary>The body of <c>secret</c>.</summary>
    internal sealed record ScriptHookSecretBody(string? StepUpToken);

    /// <summary>The secret of a webhook.</summary>
    /// <param name="Path">Where to send to.</param>
    /// <param name="Secret">The secret: it cannot be read again, and one made before counts no more.</param>
    internal sealed record ScriptHookSecretDto(string Path, string Secret);

    private static async Task<IResult> MakeSecretAsync(Guid id, string name, ScriptHookSecretBody? body, HttpContext http, [FromServices] ScriptHooks hooks, CancellationToken ct) =>
        HttpResults.From(await hooks.MakeSecretAsync(id, name, body?.StepUpToken, http.CurrentUser(), ct).ConfigureAwait(false), made => ApiResults.Ok(new ScriptHookSecretDto(made.Path, made.Secret)));

    private static async Task<IResult> TakeAsync(string key, string name, HttpContext http, [FromServices] ScriptHooks hooks, CancellationToken ct)
    {
        using var body = new MemoryStream();
        await http.Request.Body.CopyToAsync(body, ct).ConfigureAwait(false);
        var answer = await hooks.TakeAsync(key, name, http.Request.Headers[HookSignature.Header].FirstOrDefault(), body.ToArray(), ct).ConfigureAwait(false);
        return answer switch
        {
            { Code: null, Body: { } json } => Results.Text(json, "application/json", Encoding.UTF8, answer.Status),
            { Code: null } => Results.StatusCode(answer.Status),
            { Status: StatusCodes.Status401Unauthorized } => HttpResults.Problem(CommonErrors.Unauthenticated()),
            { Status: StatusCodes.Status429TooManyRequests } => HttpResults.Problem(CommonErrors.RateLimited(60)),
            { Wrong: { } wrong } => HttpResults.Problem(CommonErrors.ValidationFailed([.. wrong.Select(w => FieldError.Create(w.Key, ErrorCode.FromTrusted(w.Value)))])),
            { Status: StatusCodes.Status409Conflict } => HttpResults.Problem(Error.Conflict(answer.Code)),
            { Status: StatusCodes.Status503ServiceUnavailable } => HttpResults.Problem(Error.Create(ErrorKind.Unavailable, answer.Code)),

            // What went wrong in the script is for its author, in the log; the sender hears the code.
            _ => Results.Problem(title: answer.Code, statusCode: answer.Status, type: "https://watchpoint.dev/errors/" + answer.Code, extensions: new Dictionary<string, object?> { ["code"] = answer.Code }),
        };
    }
}
