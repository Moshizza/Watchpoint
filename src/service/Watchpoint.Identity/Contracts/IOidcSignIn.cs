using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Contracts;

/// <summary>An OIDC provider offered on the sign-in page.</summary>
/// <param name="Id">The provider id.</param>
/// <param name="Name">Its display name.</param>
public sealed record OidcProviderInfo(Guid Id, string Name);

/// <summary>Start of an OIDC sign-in (spec IDN §9 step 1).</summary>
/// <param name="ProviderId">The provider.</param>
/// <param name="Client">The client that will exchange the code (kind and instance id are bound to the state).</param>
/// <param name="Redirect">
/// Where the node sends the browser back: desktop <c>http://127.0.0.1:&lt;port&gt;/callback</c>, web <c>/app/web/auth/callback</c>,
/// mobile <c>watchpoint://auth/callback</c>.
/// </param>
/// <param name="CallbackUrl">The node's own callback URL given to the IdP, when the provider does not configure one.</param>
public sealed record OidcStartRequest(Guid ProviderId, ClientContext Client, string Redirect, string CallbackUrl);

/// <summary>
/// OpenID Connect sign-in (spec IDN §9): authorization code + PKCE S256 with <c>state</c> and <c>nonce</c>, then a
/// one-time exchange code the client trades for tokens. Sign-in steps 5–9 of §6.1 apply (status, admission, MFA,
/// session).
/// </summary>
public interface IOidcSignIn
{
    /// <summary>Lists the enabled OIDC providers (anonymous: id and name only).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The providers.</returns>
    Task<IReadOnlyList<OidcProviderInfo>> ListProvidersAsync(CancellationToken ct);

    /// <summary>Creates the state (10 min, single use) and returns the IdP authorization URL to redirect to.</summary>
    /// <param name="request">The request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The URL, <c>identity.provider.not_found</c>, a redirect validation error, or <c>identity.oidc.provider_error</c>.</returns>
    Task<Result<Uri>> StartAsync(OidcStartRequest request, CancellationToken ct);

    /// <summary>
    /// Handles the IdP redirect: consumes the state, exchanges the code, validates the ID token, provisions the user and
    /// runs the status and admission checks. Returns the client redirect URL carrying <c>exchangeCode</c> (60 s, single
    /// use) or <c>error</c> (an error code).
    /// </summary>
    /// <param name="code">The authorization code.</param>
    /// <param name="state">The state.</param>
    /// <param name="idpError">The IdP's <c>error</c> parameter, if any.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The client redirect, or <c>identity.oidc.state_invalid</c> when the state is unknown (nowhere to redirect to).</returns>
    Task<Result<string>> CallbackAsync(string? code, string? state, string? idpError, CancellationToken ct);

    /// <summary>Trades an exchange code for the sign-in outcome (tokens, or the MFA step); the client must be the one that started.</summary>
    /// <param name="exchangeCode">The exchange code.</param>
    /// <param name="client">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or <c>identity.oidc.state_invalid</c>.</returns>
    Task<Result<SignInOutcome>> ExchangeAsync(string exchangeCode, ClientContext client, CancellationToken ct);
}
