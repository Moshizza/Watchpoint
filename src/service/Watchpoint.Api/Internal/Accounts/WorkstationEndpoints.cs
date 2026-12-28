using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Accounts;

/// <summary>
/// Desktop workstation endpoints (spec DSK §11.1, IDN §12.1): enrolment codes, enrolment, list, revoke, the kiosk exit check, and
/// the certificate sign-in served on the mTLS listener only (HST §4.1 <c>Http:DesktopSignIn:Port</c>).
/// </summary>
internal static class WorkstationEndpoints
{
    public const string View = "admin.workstations.view";

    public const string Manage = "admin.workstations.manage";

    public const string DesktopSignInPath = "/api/v1/auth/desktop/sign-in";

    private const int DefaultValidMinutes = 60;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var workstations = endpoints.MapGroup("/api/v1/workstations").WithTags("Workstations");
        workstations.MapPost("/enrolment-codes", CreateCodeAsync).RequirePermission(Manage).Produces<CodeDto>(StatusCodes.Status201Created).WithName("Workstations_CreateEnrolmentCode")
            .WithSummary("Create a one-time workstation enrolment code");
        workstations.MapPost("/enroll", EnrollAsync).AllowAnonymous().Produces<EnrolledDto>(StatusCodes.Status201Created).WithName("Workstations_Enroll")
            .WithSummary("Enrol a workstation: one-time code and CSR → client certificate");
        workstations.MapGet("/", ListAsync).RequirePermission(View).Produces<IReadOnlyList<WorkstationDto>>().WithName("Workstations_ListWorkstations").WithSummary("Enrolled workstations");
        workstations.MapPost("/{id:guid}/revoke", RevokeAsync).RequirePermission(Manage).Produces(StatusCodes.Status204NoContent).WithName("Workstations_RevokeWorkstation")
            .WithSummary("Revoke a workstation: its certificate is refused and its sessions are revoked");
        workstations.MapPost("/kiosk-exit-check", KioskExitCheckAsync).AllowAnonymous().Produces(StatusCodes.Status204NoContent).WithName("Workstations_KioskExitCheck")
            .WithSummary("Check an administrator's credentials before leaving kiosk mode");
        endpoints.MapPost(DesktopSignInPath, DesktopSignInAsync).AllowAnonymous().WithTags("Auth").Produces<AuthEndpoints.SignInAnswer>().WithName("Auth_DesktopSignIn")
            .WithSummary("Sign in from an enrolled desktop workstation with its client certificate (mTLS listener only)");
    }

    /// <summary>Whether a request arrived on the desktop sign-in listener.</summary>
    /// <param name="http">The request.</param>
    /// <param name="info">The node facts.</param>
    /// <returns><see langword="true"/> on the mTLS listener.</returns>
    public static bool OnDesktopSignInListener(HttpContext http, SystemInfo info) =>
        info.DesktopSignInPort is { } port && http.Connection.LocalPort == port;

    internal sealed record CodeBody(string? Name, int? ValidMinutes);

    internal sealed record EnrollBody(string? Code, string? Csr, string? Name, string? Os, string? OsVersion, string? ShellVersion, string? ClientInstanceId);

    internal sealed record KioskExitBody(string? Login, string? Password);

    internal sealed record CodeDto(string Code, DateTimeOffset ExpiresAt);

    internal sealed record EnrolledDto(Guid WorkstationId, string CertificatePem, DateTimeOffset NotAfter);

    internal sealed record WorkstationDto(Guid Id, string Name, string Os, string? OsVersion, string ShellVersion, DateTimeOffset EnrolledAt, string? EnrolledBy,
        DateTimeOffset? LastSeenAt, DateTimeOffset CertificateNotAfter, DateTimeOffset? RevokedAt);

    private static async Task<IResult> CreateCodeAsync(CodeBody? body, HttpContext http, [FromServices] IWorkstationService workstations)
    {
        var code = await workstations.CreateEnrolmentCodeAsync(body?.Name, body?.ValidMinutes ?? DefaultValidMinutes, http.CurrentUser().UserId, http.RequestAborted)
            .ConfigureAwait(false);
        return HttpResults.From(code, c => Results.Json(new CodeDto(c.Code, c.ExpiresAt), ApiJson.Options, statusCode: StatusCodes.Status201Created));
    }

    private static async Task<IResult> EnrollAsync(EnrollBody body, HttpContext http, [FromServices] IWorkstationService workstations)
    {
        var enrolled = await workstations.EnrollAsync(new WorkstationEnrolment(body.Code ?? string.Empty, body.Csr ?? string.Empty, body.Name ?? string.Empty,
            body.Os ?? string.Empty, body.OsVersion, body.ShellVersion ?? string.Empty, body.ClientInstanceId ?? string.Empty, http.Connection.RemoteIpAddress),
            http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(enrolled, e => Results.Json(new EnrolledDto(e.WorkstationId, e.CertificatePem, e.NotAfter), ApiJson.Options,
            statusCode: StatusCodes.Status201Created));
    }

    private static async Task<IResult> ListAsync(HttpContext http, [FromServices] IWorkstationService workstations, [FromServices] IUserDirectory users)
    {
        var list = await workstations.ListAsync(http.RequestAborted).ConfigureAwait(false);
        return ApiResults.Ok(list.Select(w => new WorkstationDto(w.Id, w.Name, w.Os, w.OsVersion, w.ShellVersion, w.EnrolledAt,
            users.Get(w.EnrolledBy).TryGetValue(out var user, out _) ? user.Login : null, w.LastSeenAt, w.CertificateNotAfter, w.RevokedAt)).ToList());
    }

    private static async Task<IResult> RevokeAsync(Guid id, HttpContext http, [FromServices] IWorkstationService workstations) =>
        HttpResults.From(await workstations.RevokeAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> KioskExitCheckAsync(KioskExitBody body, HttpContext http, [FromServices] IAuthenticationService authentication)
    {
        var client = new ClientContext(ClientKind.Desktop, "kiosk-exit-check", RemoteIp: http.Connection.RemoteIpAddress,
            UserAgent: http.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null);
        var checkedExit = await authentication.CheckKioskExitAsync(body.Login ?? string.Empty, body.Password ?? string.Empty, client, http.RequestAborted)
            .ConfigureAwait(false);
        return HttpResults.From(checkedExit);
    }

    private static async Task<IResult> DesktopSignInAsync(AuthEndpoints.SignInBody body, HttpContext http, [FromServices] SystemInfo info,
        [FromServices] IWorkstationService workstations, [FromServices] IAuthenticationService authentication)
    {
        // Only on the mTLS listener: elsewhere this path does not exist.
        if (!OnDesktopSignInListener(http, info))
        {
            return HttpResults.Problem(Error.NotFound(CommonErrorCodes.NotFound.Value));
        }

        var fields = new List<FieldError>();
        if (string.IsNullOrEmpty(body.Login))
        {
            fields.Add(FieldError.Create("/login", CommonErrorCodes.ValueRequired));
        }

        if (string.IsNullOrEmpty(body.Password))
        {
            fields.Add(FieldError.Create("/password", CommonErrorCodes.ValueRequired));
        }

        var client = AuthEndpoints.Client(http, body.ClientKind, body.ClientInstanceId, null, body.Side, fields);
        if (client is { Kind: not ClientKind.Desktop })
        {
            fields.Add(FieldError.Create("/clientKind", CommonErrorCodes.ValueNotAllowed));
        }

        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var certificate = http.Connection.ClientCertificate ?? await http.Connection.GetClientCertificateAsync(http.RequestAborted).ConfigureAwait(false);
        if (certificate is null)
        {
            return HttpResults.Problem(WorkstationErrors.CertificateInvalid());
        }

        var workstation = await workstations.AuthenticateAsync(certificate, null, http.RequestAborted).ConfigureAwait(false);
        if (!workstation.TryGetValue(out var workstationId, out var refused))
        {
            return HttpResults.Problem(refused);
        }

        // The workstation id comes from the certificate; the body's value is ignored.
        var verified = client! with { WorkstationId = workstationId.ToString(), WorkstationVerified = true };
        var outcome = await authentication.SignInLocalAsync(new SignInRequest(body.Login!, body.Password!, verified), http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(outcome, o => AuthEndpoints.Outcome(o, http));
    }
}
