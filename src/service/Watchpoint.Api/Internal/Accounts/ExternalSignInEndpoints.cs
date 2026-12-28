using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Accounts;

/// <summary>
/// OpenID Connect sign-in (spec IDN §9) and the administration of external identity providers (IDN §8–§9). Provider
/// secrets go in, never out: the provider JSON only says whether one is set (<c>hasSecret</c>).
/// </summary>
internal static class ExternalSignInEndpoints
{
    public const string UsersEdit = "config.users.edit";

    public const string CallbackPath = "/api/v1/auth/oidc/callback";

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var oidc = endpoints.MapGroup("/api/v1/auth/oidc").WithTags("Auth");
        oidc.MapGet("/providers", ListOidcProvidersAsync).AllowAnonymous().Produces<IReadOnlyList<OidcProviderInfo>>().WithName("Auth_ListOidcProviders").WithSummary("Enabled OpenID Connect providers (sign-in buttons)");
        oidc.MapGet("/{providerId:guid}/start", StartAsync).AllowAnonymous().WithName("Auth_StartOidc").WithSummary("Start an OpenID Connect sign-in (302 to the provider)");
        oidc.MapGet("/callback", CallbackAsync).AllowAnonymous().WithName("Auth_OidcCallback").WithSummary("Provider redirect target (302 to the client with an exchange code)");
        oidc.MapPost("/exchange", ExchangeAsync).AllowAnonymous().Produces<AuthEndpoints.SignInAnswer>().WithName("Auth_ExchangeOidc").WithSummary("Exchange the one-time code for tokens");

        var providers = endpoints.MapGroup("/api/v1/identity-providers").WithTags("Identity providers");
        providers.MapGet("/", ListProvidersAsync).RequirePermission(AuthEndpoints.UsersView).Produces<PageDto<IdentityProvider>>().WithName("IdentityProviders_List").WithSummary("LDAP and OIDC providers");
        providers.MapGet("/{id:guid}", GetProviderAsync).RequirePermission(AuthEndpoints.UsersView).Produces<IdentityProvider>().WithName("IdentityProviders_Get").WithSummary("One provider");
        providers.MapPost("/", CreateProviderAsync).RequirePermission(UsersEdit).ConfigurationEndpoint().Produces<IdentityProvider>(StatusCodes.Status201Created).WithName("IdentityProviders_Create").WithSummary("Create a provider (administrators)");
        providers.MapPost("/test", TestProviderAsync).RequirePermission(UsersEdit).ConfigurationEndpoint().Heavy().Produces<ProviderTestResult>().WithName("IdentityProviders_Test")
            .WithSummary("Test the settings of a provider, saved or not (administrators, audited); with id and without secret the stored one is used");
        providers.MapPut("/{id:guid}", UpdateProviderAsync).RequirePermission(UsersEdit).ConfigurationEndpoint().Versioned().Produces<IdentityProvider>().WithName("IdentityProviders_Update")
            .WithSummary("Replace a provider; secret omitted keeps it, empty removes it");
        providers.MapDelete("/{id:guid}", DeleteProviderAsync).RequirePermission(UsersEdit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("IdentityProviders_Delete").WithSummary("Delete a provider and its account links");
    }

    internal sealed record ExchangeBody(string? ExchangeCode, string? ClientKind, string? ClientInstanceId, string? WorkstationId, string? Side = null,
        string? WorkstationName = null);

    internal sealed record ProviderBody(string? Name, IdentityProviderKind? Kind, bool? Enabled, int? Order, ProvisioningMode? Provisioning,
        IReadOnlyList<DirectoryGroupMapping>? Mappings, LdapProviderSettings? Ldap, OidcProviderSettings? Oidc, string? Secret)
    {
        public IdentityProviderDraft Draft() => new(Name ?? string.Empty, Kind ?? (IdentityProviderKind)(-1), Enabled ?? true, Order ?? 0,
            Provisioning ?? ProvisioningMode.Jit, Mappings, Ldap, Oidc);
    }

    internal sealed record ProviderTestBody(Guid? Id, ProviderBody? Provider, string? Login);

    private static async Task<IResult> ListOidcProvidersAsync(HttpContext http, [FromServices] IOidcSignIn oidc) =>
        ApiResults.Ok(await oidc.ListProvidersAsync(http.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> StartAsync(Guid providerId, string? clientKind, string? clientInstanceId, string? redirect, string? workstationId, string? side,
        HttpContext http, [FromServices] IOidcSignIn oidc)
    {
        var fields = new List<FieldError>();
        if (string.IsNullOrEmpty(redirect))
        {
            fields.Add(FieldError.Create("/redirect", CommonErrorCodes.ValueRequired));
        }

        var client = AuthEndpoints.Client(http, clientKind, clientInstanceId, workstationId, side, fields);
        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var callback = $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}{CallbackPath}";
        var started = await oidc.StartAsync(new OidcStartRequest(providerId, client!, redirect!, callback), http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(started, url => Results.Redirect(url.AbsoluteUri));
    }

    private static async Task<IResult> CallbackAsync(string? code, string? state, string? error, HttpContext http, [FromServices] IOidcSignIn oidc)
    {
        // Without a valid state there is no client to send back to: 401 problem. Every other failure is a redirect to the
        // client with ?error=<code>, so the client can show it.
        var redirect = await oidc.CallbackAsync(code, state, error, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(redirect, url => Results.Redirect(url));
    }

    private static async Task<IResult> ExchangeAsync(ExchangeBody body, HttpContext http, [FromServices] IOidcSignIn oidc)
    {
        var fields = new List<FieldError>();
        if (string.IsNullOrEmpty(body.ExchangeCode))
        {
            fields.Add(FieldError.Create("/exchangeCode", CommonErrorCodes.ValueRequired));
        }

        var client = AuthEndpoints.Client(http, body.ClientKind, body.ClientInstanceId, body.WorkstationId, body.Side, fields, body.WorkstationName);
        if (fields.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var outcome = await oidc.ExchangeAsync(body.ExchangeCode!, client!, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(outcome, o => AuthEndpoints.Outcome(o, http));
    }

    private static async Task<IResult> ListProvidersAsync(HttpContext http, [FromServices] IIdentityProviderStore store) =>
        ApiResults.Page(await store.ListAsync(http.RequestAborted).ConfigureAwait(false), null);

    private static async Task<IResult> GetProviderAsync(Guid id, HttpContext http, [FromServices] IIdentityProviderStore store) =>
        HttpResults.From(await store.GetAsync(id, http.RequestAborted).ConfigureAwait(false), p => HttpResults.Versioned(p, p.Version));

    private static async Task<IResult> CreateProviderAsync(ProviderBody body, HttpContext http, [FromServices] IIdentityProviderStore store) =>
        HttpResults.From(await store.CreateAsync(body.Draft(), body.Secret, Context(http), http.RequestAborted).ConfigureAwait(false),
            p => HttpResults.CreatedVersioned("/api/v1/identity-providers/" + p.Id, p, p.Version));

    private static async Task<IResult> UpdateProviderAsync(Guid id, ProviderBody body, HttpContext http, [FromServices] IIdentityProviderStore store) =>
        HttpResults.From(await store.UpdateAsync(id, body.Draft(), body.Secret, http.ExpectedVersion() ?? -1, Context(http), http.RequestAborted).ConfigureAwait(false),
            p => HttpResults.Versioned(p, p.Version));

    private static async Task<IResult> TestProviderAsync(ProviderTestBody body, HttpContext http, [FromServices] IIdentityProviderTester tester) => body.Provider is { } provider
        ? HttpResults.From(await tester.TestAsync(body.Id, provider.Draft(), provider.Secret, body.Login, Context(http), http.RequestAborted).ConfigureAwait(false), ApiResults.Ok)
        : HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/provider", CommonErrorCodes.ValueRequired)]));

    private static async Task<IResult> DeleteProviderAsync(Guid id, HttpContext http, [FromServices] IIdentityProviderStore store) =>
        HttpResults.From(await store.DeleteAsync(id, Context(http), http.RequestAborted).ConfigureAwait(false));

    private static ChangeContext Context(HttpContext http) => new(http.CurrentUser().UserId, "api");
}
