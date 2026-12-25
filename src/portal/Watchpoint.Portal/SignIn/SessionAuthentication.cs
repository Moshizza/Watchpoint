using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Watchpoint.Portal.SignIn;

/// <summary>Authenticates a request by its session. A sign-in that is not complete authenticates nobody.</summary>
internal sealed class SessionAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, SessionStore sessions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "Session";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var session = await sessions.FindAsync(Context, Context.RequestAborted);
        Context.Features.Set(session);
        if (session?.Actor is null)
        {
            return AuthenticateResult.NoResult();
        }

        // The session is part of the identity, so an antiforgery token is good for one session only.
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, $"{session.UserId:N}.{Convert.ToHexStringLower(session.Id)}")], Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Name));
    }
}
