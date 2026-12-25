using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.SignIn;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Web;

internal sealed record PasswordRequest(string Email, string Password);

internal sealed record CodeRequest(string Code);

internal sealed record ForgottenRequest(string Email);

internal sealed record NewPasswordRequest(Guid UserId, string Token, string Password);

internal sealed record StageView(SessionStage Stage);

internal sealed record MeView(Guid Id, string DisplayName, Guid? OrganisationId, IEnumerable<string> Roles, IEnumerable<Permission> Permissions);

/// <summary><paramref name="CsrfToken"/> goes into the header <c>X-Csrf-Token</c> of every change; a new session needs a new one.</summary>
internal sealed record SessionView(string Stage, string CsrfToken, MeView? User);

internal static class Endpoints
{
    /// <summary>The rate limit of everything that tries a password, a code or a link.</summary>
    public const string SignInLimit = "signIn";

    private const int LongestSecret = 1024;

    public static void MapPortal(this IEndpointRouteBuilder routes)
    {
        MapSession(routes.MapGroup("/api/v1/session"));
        MapAccounts(routes.MapGroup("/api/v1"));
    }

    /// <summary>Asks for a permission. An endpoint without one, and without <c>AllowAnonymous</c>, answers nobody (the fallback policy).</summary>
    private static RouteHandlerBuilder Needs(this RouteHandlerBuilder endpoint, Permission permission) => endpoint.RequireAuthorization(permission.ToString());

    private static void MapSession(RouteGroupBuilder session)
    {
        session.AllowAnonymous();
        session.MapGet("", (HttpContext context, IAntiforgery antiforgery) =>
        {
            var current = context.Features.Get<CurrentSession>();
            var me = current?.Actor is { } actor
                ? new MeView(actor.UserId, actor.DisplayName, actor.OrganisationId, actor.Roles.Order(StringComparer.Ordinal), Enum.GetValues<Permission>().Where(actor.May))
                : null;
            context.Response.Headers.CacheControl = "no-store";
            var stage = current is null ? "none" : System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(current.Stage.ToString());
            return new SessionView(stage, antiforgery.GetAndStoreTokens(context).RequestToken!, me);
        });
        session.MapDelete("", async (HttpContext context, SessionStore sessions, CancellationToken ct) =>
        {
            await sessions.EndCurrentAsync(context, ct);
            return Results.NoContent();
        });

        var limited = session.MapGroup("").RequireRateLimiting(SignInLimit);
        limited.MapPost("", async (PasswordRequest request, HttpContext context, SignInService signIn, CancellationToken ct) =>
            Stage(TooLong(request.Email, request.Password) ? Problems.SignInRefused : await signIn.PasswordAsync(context, request.Email, request.Password, ct)));
        limited.MapPost("second-factor", async (CodeRequest request, HttpContext context, SignInService signIn, CancellationToken ct) =>
            Stage(TooLong(request.Code) ? Problems.SignInRefused : await signIn.SecondFactorAsync(context, request.Code, ct)));
        limited.MapPost("second-factor/setup", async (HttpContext context, SignInService signIn, CancellationToken ct) =>
            (await signIn.StartSetupAsync(context, ct)).ToResult());
        limited.MapPost("second-factor/confirm", async (CodeRequest request, HttpContext context, SignInService signIn, CancellationToken ct) =>
            (TooLong(request.Code) ? Problems.CodeWrong : await signIn.ConfirmSetupAsync(context, request.Code, ct)).ToResult());
        limited.MapPost("password", async (NewPasswordRequest request, SignInService signIn, CancellationToken ct) =>
            (TooLong(request.Token) ? Problems.LinkInvalid : TooLong(request.Password) ? Problems.PasswordWeak
                : await signIn.SetPasswordAsync(request.UserId, request.Token, request.Password, ct)).ToResult());
        limited.MapPost("password/forgotten", async (ForgottenRequest request, AccountService accounts, CancellationToken ct) =>
        {
            if (!TooLong(request.Email))
            {
                await accounts.ForgottenAsync(request.Email, ct);
            }

            return Results.Accepted();
        });
        limited.MapGet("staff", async (IAuthenticationSchemeProvider schemes) => await schemes.GetSchemeAsync(StaffSignIn.Name) is null
            ? Problems.NotFound.ToResult()
            : Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [StaffSignIn.Name]));
    }

    private static void MapAccounts(RouteGroupBuilder api)
    {
        api.MapGet("organisations", (Guid? after, Actor actor, AccountService accounts, CancellationToken ct) => accounts.OrganisationsAsync(actor, after, ct))
            .Needs(Permission.ReadOrganisations);
        api.MapPost("organisations", async (NewOrganisation request, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.AddOrganisationAsync(actor, request, ct)).ToResult(o => Results.Created($"/api/v1/organisations/{o.Id}", o))).Needs(Permission.WriteOrganisations);
        api.MapGet("organisations/{id:guid}", async (Guid id, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.OrganisationAsync(actor, id, ct)).ToResult()).Needs(Permission.ReadOrganisations);
        api.MapPut("organisations/{id:guid}", async (Guid id, OrganisationChange request, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.ChangeOrganisationAsync(actor, id, request, ct)).ToResult()).Needs(Permission.WriteOrganisations);
        api.MapPut("organisations/{partner:guid}/customers/{customer:guid}", async (Guid partner, Guid customer, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.SetCustomerAsync(actor, partner, customer, linked: true, ct)).ToResult()).Needs(Permission.WriteOrganisations);
        api.MapDelete("organisations/{partner:guid}/customers/{customer:guid}", async (Guid partner, Guid customer, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.SetCustomerAsync(actor, partner, customer, linked: false, ct)).ToResult()).Needs(Permission.WriteOrganisations);

        api.MapGet("users", (Guid? organisation, bool? staff, Guid? after, Actor actor, AccountService accounts, CancellationToken ct) =>
            accounts.UsersAsync(actor, organisation, staff ?? false, after, ct)).Needs(Permission.ReadUsers);

        // WriteUsers or WriteStaff: the service knows whose account it is.
        api.MapPost("users", async (NewUser request, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.AddUserAsync(actor, request, ct)).ToResult(u => Results.Created($"/api/v1/users/{u.Id}", u))).Needs(Permission.WriteUsers);
        api.MapPut("users/{id:guid}", async (Guid id, UserChange request, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.ChangeUserAsync(actor, id, request, ct)).ToResult()).Needs(Permission.ReadUsers);
        api.MapPost("users/{id:guid}/invitation", async (Guid id, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.InviteAsync(actor, id, ct)).ToResult()).Needs(Permission.WriteUsers);
        api.MapDelete("users/{id:guid}/second-factor", async (Guid id, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.ResetSecondFactorAsync(actor, id, ct)).ToResult()).Needs(Permission.WriteUsers);

        api.MapGet("audit", async (long? before, PortalDbContext db, CancellationToken ct) =>
            await db.Audit.AsNoTracking().Where(a => before == null || a.Id < before).OrderByDescending(a => a.Id).Take(100)
                .Select(a => new AuditView(a.Id, a.At, a.ActorId, a.Action, a.SubjectId, a.OrganisationId, a.Details)).ToListAsync(ct)).Needs(Permission.ReadAudit);
    }

    private static IResult Stage(Outcome<SessionStage> outcome) => outcome.ToResult(stage => Results.Ok(new StageView(stage)));

    private static bool TooLong(params ReadOnlySpan<string> values)
    {
        foreach (var value in values)
        {
            if (value.Length > LongestSecret)
            {
                return true;
            }
        }

        return false;
    }
}

internal sealed record AuditView(long Id, DateTimeOffset At, Guid? ActorId, string Action, Guid? SubjectId, Guid? OrganisationId, string Details);
