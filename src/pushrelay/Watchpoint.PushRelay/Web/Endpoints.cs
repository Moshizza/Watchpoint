using Watchpoint.PushRelay.Push;
using Watchpoint.PushRelay.Sites;
using Watchpoint.PushRelay.Tokens;

namespace Watchpoint.PushRelay.Web;

/// <summary>What sites may ask (spec PSH §3). Each service checks the signature itself, before it looks at the body.</summary>
internal static class Endpoints
{
    public static void MapRelay(this IEndpointRouteBuilder routes)
    {
        var v1 = routes.MapGroup("/v1");
        v1.MapPost("sites/register", async (HttpContext http, SiteRegistration sites, CancellationToken ct) => (await sites.RegisterAsync(http, ct)).ToResult());
        v1.MapPost("tokens", async (HttpContext http, TokenService tokens, CancellationToken ct) => (await tokens.AddAsync(http, ct)).ToResult());
        v1.MapPost("tokens/renew", async (HttpContext http, TokenService tokens, CancellationToken ct) => (await tokens.RenewAsync(http, ct)).ToResult());
        v1.MapPost("tokens/remove", async (HttpContext http, TokenService tokens, CancellationToken ct) => (await tokens.RemoveAsync(http, ct)).ToResult());
        v1.MapPost("push", async (HttpContext http, PushService push, CancellationToken ct) => (await push.PushAsync(http, ct)).ToResult());
        v1.MapPost("licences/revoked", async (HttpContext http, LicenceRevocation revocation, CancellationToken ct) => (await revocation.RevokeAsync(http, ct)).ToResult());
        v1.MapHealthChecks("health");
    }
}
