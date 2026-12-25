using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Watchpoint.Portal.Accounts;

namespace Watchpoint.Portal.SignIn;

/// <summary>Authenticates a request by its session, or a service account by its token. A sign-in that is not complete authenticates nobody.</summary>
internal sealed class SessionAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, SessionStore sessions, ServiceAccounts services)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "Session";
    private const string Bearer = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // A request with a token is the program's, whatever cookies it has: a page of another site cannot send this header.
        if (Context.Request.Headers.Authorization.ToString() is { Length: > 0 } header)
        {
            if (!header.StartsWith(Bearer, StringComparison.Ordinal) || await services.FindAsync(header[Bearer.Length..], Context.RequestAborted) is not { } service)
            {
                return AuthenticateResult.Fail("The token is not valid.");
            }

            Context.Features.Set(service);
            return Success($"service.{service.UserId:N}");
        }

        var session = await sessions.FindAsync(Context, Context.RequestAborted);
        Context.Features.Set(session);
        if (session?.Actor is null)
        {
            return AuthenticateResult.NoResult();
        }

        Context.Features.Set(session.Actor);

        // The session is part of the identity, so an antiforgery token is good for one session only.
        return Success($"{session.UserId:N}.{Convert.ToHexStringLower(session.Id)}");
    }

    private static AuthenticateResult Success(string id) => AuthenticateResult.Success(
        new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], Name)), Name));
}
