using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Notifications;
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
internal sealed record SessionView(PageStage Stage, string CsrfToken, bool StaffSignIn, MeView? User);

/// <summary>How far the sign-in is; <c>None</c>: not begun.</summary>
internal enum PageStage
{
    None,
    SecondFactorSetup,
    SecondFactor,
    Complete,
}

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
    internal static RouteHandlerBuilder Needs(this RouteHandlerBuilder endpoint, Permission permission) => endpoint.RequireAuthorization(permission.ToString());

    /// <summary>The name and the answer of an endpoint in the document from which the pages have their types (spec LPT §9.1).</summary>
    internal static RouteHandlerBuilder Answers<T>(this RouteHandlerBuilder endpoint, string name, int status = StatusCodes.Status200OK) => endpoint.WithName(name).Produces<T>(status);

    internal static RouteHandlerBuilder AnswersNothing(this RouteHandlerBuilder endpoint, string name, int status = StatusCodes.Status204NoContent) => endpoint.WithName(name).Produces(status);

    private static void MapSession(RouteGroupBuilder session)
    {
        session.AllowAnonymous();
        session.MapGet("", async (HttpContext context, IAntiforgery antiforgery, IAuthenticationSchemeProvider schemes) =>
        {
            var current = context.Features.Get<CurrentSession>();
            var me = current?.Actor is { } actor
                ? new MeView(actor.UserId, actor.DisplayName, actor.OrganisationId, actor.Roles.Order(StringComparer.Ordinal), Enum.GetValues<Permission>().Where(actor.May))
                : null;
            var stage = current?.Stage switch
            {
                null => PageStage.None,
                SessionStage.SecondFactorSetup => PageStage.SecondFactorSetup,
                SessionStage.SecondFactor => PageStage.SecondFactor,
                _ => PageStage.Complete,
            };
            return new SessionView(stage, antiforgery.GetAndStoreTokens(context).RequestToken!, await schemes.GetSchemeAsync(StaffSignIn.Name) is not null, me);
        }).Answers<SessionView>("getSession");
        session.MapDelete("", async (HttpContext context, SessionStore sessions, CancellationToken ct) =>
        {
            await sessions.EndCurrentAsync(context, ct);
            return Results.NoContent();
        }).AnswersNothing("signOut");

        var limited = session.MapGroup("").RequireRateLimiting(SignInLimit);
        limited.MapPost("", async (PasswordRequest request, HttpContext context, SignInService signIn, CancellationToken ct) =>
            Stage(TooLong(request.Email, request.Password) ? Problems.SignInRefused : await signIn.PasswordAsync(context, request.Email, request.Password, ct))).Answers<StageView>("signIn");
        limited.MapPost("second-factor", async (CodeRequest request, HttpContext context, SignInService signIn, CancellationToken ct) =>
            Stage(TooLong(request.Code) ? Problems.SignInRefused : await signIn.SecondFactorAsync(context, request.Code, ct))).Answers<StageView>("sendCode");
        limited.MapPost("second-factor/setup", async (HttpContext context, SignInService signIn, CancellationToken ct) =>
            (await signIn.StartSetupAsync(context, ct)).ToResult()).Answers<SecondFactorSetup>("startSecondFactor");
        limited.MapPost("second-factor/confirm", async (CodeRequest request, HttpContext context, SignInService signIn, CancellationToken ct) =>
            (TooLong(request.Code) ? Problems.CodeWrong : await signIn.ConfirmSetupAsync(context, request.Code, ct)).ToResult()).Answers<RecoveryCodes>("confirmSecondFactor");
        limited.MapPost("password", async (NewPasswordRequest request, SignInService signIn, CancellationToken ct) =>
            (TooLong(request.Token) ? Problems.LinkInvalid : TooLong(request.Password) ? Problems.PasswordWeak
                : await signIn.SetPasswordAsync(request.UserId, request.Token, request.Password, ct)).ToResult()).AnswersNothing("setPassword");
        limited.MapPost("password/forgotten", (ForgottenRequest request, MailQueue mails) =>
        {
            if (!TooLong(request.Email))
            {
                mails.Forgotten(request.Email);
            }

            return Results.Accepted();
        }).AnswersNothing("forgotPassword", StatusCodes.Status202Accepted);
        limited.MapGet("staff", async (IAuthenticationSchemeProvider schemes) => await schemes.GetSchemeAsync(StaffSignIn.Name) is null
            ? Problems.NotFound.ToResult()
            : Results.Challenge(new AuthenticationProperties { RedirectUri = Pages.Staff }, [StaffSignIn.Name])).AnswersNothing("signInStaff", StatusCodes.Status302Found);
    }

    private static void MapAccounts(RouteGroupBuilder api)
    {
        api.MapGet("organisations", async (string? kind, string? search, string? reference, Guid? after, Actor actor, AccountService accounts, CancellationToken ct) =>
            QueryName.TryRead<OrganisationKind>(kind, out var wanted) ? Results.Ok(await accounts.OrganisationsAsync(actor, wanted, search, reference, after, ct)) : Problems.Invalid.ToResult())
            .Needs(Permission.ReadOrganisations).Answers<IReadOnlyList<OrganisationView>>("listOrganisations");
        api.MapPost("organisations", async (NewOrganisation request, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.AddOrganisationAsync(actor, request, ct)).ToResult(o => Results.Created($"/api/v1/organisations/{o.Id}", o))).Needs(Permission.WriteOrganisations).Answers<OrganisationView>("addOrganisation", StatusCodes.Status201Created);
        api.MapGet("organisations/{id:guid}", async (Guid id, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.OrganisationAsync(actor, id, ct)).ToResult()).Needs(Permission.ReadOrganisations).Answers<OrganisationView>("getOrganisation");
        api.MapPut("organisations/{id:guid}", async (Guid id, OrganisationChange request, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.ChangeOrganisationAsync(actor, id, request, ct)).ToResult()).Needs(Permission.WriteOrganisations).Answers<OrganisationView>("changeOrganisation");
        api.MapPut("organisations/{partner:guid}/customers/{customer:guid}", async (Guid partner, Guid customer, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.SetCustomerAsync(actor, partner, customer, linked: true, ct)).ToResult()).Needs(Permission.WriteOrganisations).AnswersNothing("addCustomer");
        api.MapDelete("organisations/{partner:guid}/customers/{customer:guid}", async (Guid partner, Guid customer, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.SetCustomerAsync(actor, partner, customer, linked: false, ct)).ToResult()).Needs(Permission.WriteOrganisations).AnswersNothing("removeCustomer");

        api.MapGet("users", (Guid? organisation, bool? staff, Guid? after, Actor actor, AccountService accounts, CancellationToken ct) =>
            accounts.UsersAsync(actor, organisation, staff ?? false, after, ct)).Needs(Permission.ReadUsers).Answers<IReadOnlyList<UserView>>("listUsers");

        api.MapGet("users/{id:guid}", async (Guid id, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.UserAsync(actor, id, ct)).ToResult()).Needs(Permission.ReadUsers).Answers<UserView>("getUser");

        // WriteUsers or WriteStaff: the service knows whose account it is.
        api.MapPost("users", async (NewUser request, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.AddUserAsync(actor, request, ct)).ToResult(u => Results.Created($"/api/v1/users/{u.Id}", u))).Needs(Permission.WriteUsers).Answers<UserView>("addUser", StatusCodes.Status201Created);
        api.MapPut("users/{id:guid}", async (Guid id, UserChange request, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.ChangeUserAsync(actor, id, request, ct)).ToResult()).Needs(Permission.ReadUsers).Answers<UserView>("changeUser");
        api.MapPost("users/{id:guid}/invitation", async (Guid id, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.InviteAsync(actor, id, ct)).ToResult()).Needs(Permission.WriteUsers).AnswersNothing("inviteUser");
        api.MapDelete("users/{id:guid}/second-factor", async (Guid id, Actor actor, AccountService accounts, CancellationToken ct) =>
            (await accounts.ResetSecondFactorAsync(actor, id, ct)).ToResult()).Needs(Permission.WriteUsers).AnswersNothing("resetSecondFactor");

        api.MapGet("audit", async (long? before, PortalDbContext db, CancellationToken ct) =>
            await db.Audit.AsNoTracking().Where(a => before == null || a.Id < before).OrderByDescending(a => a.Id).Take(100)
                .Select(a => new AuditView(a.Id, a.At, a.ActorId,
                    db.Users.Where(u => u.Id == a.ActorId).Select(u => u.DisplayName).FirstOrDefault() ?? db.ServiceAccounts.Where(s => s.Id == a.ActorId).Select(s => s.Name).FirstOrDefault(),
                    a.Action, a.SubjectId, a.OrganisationId, db.Organisations.Where(o => o.Id == a.OrganisationId).Select(o => o.Name).FirstOrDefault(), a.Details)).ToListAsync(ct)).Needs(Permission.ReadAudit).Answers<IReadOnlyList<AuditView>>("listAudit");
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

internal sealed record AuditView(
    long Id, DateTimeOffset At, Guid? ActorId, string? ActorName, string Action, Guid? SubjectId, Guid? OrganisationId, string? OrganisationName, string Details);
