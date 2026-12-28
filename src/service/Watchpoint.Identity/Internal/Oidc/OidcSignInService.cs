using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Providers;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Internal.Oidc;

/// <summary>HTTP access to identity providers (discovery, JWKS, token endpoint); the handler is replaced in tests.</summary>
internal sealed class OidcHttp : IDisposable
{
    internal const int MaxResponseBytes = 1024 * 1024;

    public OidcHttp()
        : this(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false })
    {
    }

    public OidcHttp(HttpMessageHandler handler)
    {
        Client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = MaxResponseBytes };
    }

    public HttpClient Client { get; }

    public void Dispose() => Client.Dispose();
}

/// <summary>The endpoints of a provider, from its discovery document.</summary>
internal sealed record OidcMetadata(string Issuer, Uri AuthorizationEndpoint, Uri TokenEndpoint, Uri JwksUri);

/// <summary>
/// OpenID Connect sign-in (spec IDN §9): authorization code + PKCE S256, <c>state</c> and <c>nonce</c>; the ID token is
/// validated (signature by the provider's JWKS with asymmetric algorithms only, <c>iss</c>, <c>aud</c>, <c>azp</c>,
/// <c>nonce</c>, <c>exp</c>/<c>nbf</c> with 30 s skew), claims are mapped, the user is provisioned, then the client trades a
/// one-time exchange code for the tokens.
/// </summary>
internal sealed partial class OidcSignInService : IOidcSignIn
{
    internal static readonly TimeSpan MetadataLifetime = TimeSpan.FromHours(1);
    internal static readonly TimeSpan KeysRefreshInterval = TimeSpan.FromSeconds(30);
    internal const string MobileRedirect = "watchpoint://auth/callback";
    internal const string WebRedirect = WebClientOptions.AppPath + "/auth/callback";

    private static readonly string[] _algorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512,
    ];

    private readonly IdentityProviderStore _store;
    private readonly ExternalAccountProvisioner _provisioner;
    private readonly AuthenticationService _authentication;
    private readonly OidcStateStore _states;
    private readonly OidcHttp _http;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;
    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false };
    private readonly ConcurrentDictionary<string, (OidcMetadata Metadata, DateTimeOffset FetchedAt)> _metadata = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (SecurityKey[] Keys, DateTimeOffset FetchedAt)> _keys = new(StringComparer.Ordinal);

    public OidcSignInService(IdentityProviderStore store, ExternalAccountProvisioner provisioner, AuthenticationService authentication, OidcStateStore states, OidcHttp http,
        TimeProvider clock, ILogger<OidcSignInService>? logger = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _provisioner = provisioner ?? throw new ArgumentNullException(nameof(provisioner));
        _authentication = authentication ?? throw new ArgumentNullException(nameof(authentication));
        _states = states ?? throw new ArgumentNullException(nameof(states));
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger;
    }

    public async Task<IReadOnlyList<OidcProviderInfo>> ListProvidersAsync(CancellationToken ct) =>
        (await _store.ListAsync(ct).ConfigureAwait(false))
            .Where(p => p.Enabled && p.Kind == IdentityProviderKind.Oidc && p.Oidc is not null)
            .Select(p => new OidcProviderInfo(p.Id, p.Name))
            .ToList();

    /// <summary>
    /// Whether a redirect is allowed for a client kind (spec IDN §9, IDN-U-047, IDN-U-048): desktop exactly
    /// <c>http://127.0.0.1:&lt;port&gt;/callback</c> (RFC 8252 loopback, any port), web exactly <c>/app/web/auth/callback</c>
    /// (same origin), mobile exactly <c>watchpoint://auth/callback</c>; nothing for API clients.
    /// </summary>
    internal static bool IsAllowedRedirect(ClientKind kind, string? redirect)
    {
        if (string.IsNullOrEmpty(redirect))
        {
            return false;
        }

        return kind switch
        {
            ClientKind.Desktop => LoopbackRedirect().Match(redirect) is { Success: true } m && int.TryParse(m.Groups[1].ValueSpan, out var port) && port is > 0 and <= 65535,
            ClientKind.Web => string.Equals(redirect, WebRedirect, StringComparison.Ordinal),
            ClientKind.Mobile => string.Equals(redirect, MobileRedirect, StringComparison.Ordinal),
            _ => false,
        };
    }

    [GeneratedRegex("\\Ahttp://127\\.0\\.0\\.1:([0-9]{1,5})/callback\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex LoopbackRedirect();

    public async Task<Result<Uri>> StartAsync(OidcStartRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsAllowedRedirect(request.Client.Kind, request.Redirect))
        {
            return request.Client.Kind == ClientKind.Api
                ? IdentityErrors.ClientNotAllowed()
                : CommonErrors.ValidationFailed([FieldError.Create("/redirect", CommonErrorCodes.ValueNotAllowed)]);
        }

        if (await EnabledProviderAsync(request.ProviderId, ct).ConfigureAwait(false) is not { } provider)
        {
            return IdentityErrors.ProviderNotFound(request.ProviderId);
        }

        var settings = provider.Oidc!;
        var metadata = await GetMetadataAsync(provider, ct).ConfigureAwait(false);
        if (!metadata.TryGetValue(out var endpoints, out var error))
        {
            return error;
        }

        var callback = settings.CallbackUrl ?? request.CallbackUrl;
        var verifier = OidcStateStore.NewRandom();
        var nonce = OidcStateStore.NewRandom();
        var state = _states.AddState(expires => new OidcState(provider.Id, request.Client, request.Redirect, callback, verifier, nonce, expires));
        if (state is null)
        {
            return IdentityErrors.RateLimited();
        }

        var query = new StringBuilder();
        Append(query, "response_type", "code");
        Append(query, "client_id", settings.ClientId);
        Append(query, "redirect_uri", callback);
        Append(query, "scope", string.Join(' ', settings.EffectiveScopes));
        Append(query, "state", state);
        Append(query, "nonce", nonce);
        Append(query, "code_challenge", OidcStateStore.Challenge(verifier));
        Append(query, "code_challenge_method", "S256");
        var authorize = endpoints.AuthorizationEndpoint.ToString();
        return new Uri(authorize + (authorize.Contains('?', StringComparison.Ordinal) ? "&" : "?") + query);
    }

    public async Task<Result<string>> CallbackAsync(string? code, string? state, string? idpError, CancellationToken ct)
    {
        var pending = _states.TakeState(state);
        if (pending is null)
        {
            // Unknown, used or expired: there is nowhere trustworthy to send the browser.
            return IdentityErrors.OidcStateInvalid();
        }

        var outcome = await CompleteCallbackAsync(pending, code, idpError, ct).ConfigureAwait(false);
        if (!outcome.TryGetValue(out var exchangeCode, out var error))
        {
            Failed(pending.ProviderId, error.Code.Value, "callback");
            return AppendQuery(pending.Redirect, "error", error.Code.Value);
        }

        return AppendQuery(pending.Redirect, "exchangeCode", exchangeCode);
    }

    public async Task<Result<SignInOutcome>> ExchangeAsync(string exchangeCode, ClientContext client, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);

        // Single use whoever presents it; bound to the client that started the sign-in (login CSRF, stolen redirect).
        var exchange = _states.TakeExchange(exchangeCode);
        if (exchange is null || exchange.Client.Kind != client.Kind ||
            !string.Equals(exchange.Client.ClientInstanceId, client.ClientInstanceId, StringComparison.Ordinal))
        {
            return IdentityErrors.OidcStateInvalid();
        }

        return await _authentication.CompleteExternalSignInAsync(exchange.User, client, "oidc", ct).ConfigureAwait(false);
    }

    private async Task<Result<string>> CompleteCallbackAsync(OidcState pending, string? code, string? idpError, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(idpError) || string.IsNullOrEmpty(code) || code.Length > 4096)
        {
            return IdentityErrors.OidcProviderError();
        }

        if (await EnabledProviderAsync(pending.ProviderId, ct).ConfigureAwait(false) is not { } provider)
        {
            return IdentityErrors.ProviderNotFound(pending.ProviderId);
        }

        var metadata = await GetMetadataAsync(provider, ct).ConfigureAwait(false);
        if (!metadata.TryGetValue(out var endpoints, out var metadataError))
        {
            return metadataError;
        }

        var idToken = await RedeemCodeAsync(provider, endpoints, pending, code, ct).ConfigureAwait(false);
        if (!idToken.TryGetValue(out var rawToken, out var redeemError))
        {
            return redeemError;
        }

        var validated = await ValidateIdTokenAsync(provider, endpoints, rawToken, pending.Nonce, ct).ConfigureAwait(false);
        if (!validated.TryGetValue(out var token, out var tokenError))
        {
            return tokenError;
        }

        var account = MapClaims(provider.Oidc!, token);
        if (account is null)
        {
            Failed(provider.Id, "identity.oidc.token_invalid", "claims");
            return IdentityErrors.OidcTokenInvalid();
        }

        var user = await _provisioner.ProvisionAsync(provider, account, ct).ConfigureAwait(false);
        if (!user.TryGetValue(out var signedIn, out var provisionError))
        {
            return provisionError;
        }

        if (await _authentication.CheckExternalSignInAsync(signedIn.Id, pending.Client, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        return _states.AddExchange(provider.Id, signedIn.Id, pending.Client) is { } exchangeCode ? exchangeCode : IdentityErrors.RateLimited();
    }

    private async Task<IdentityProvider?> EnabledProviderAsync(Guid id, CancellationToken ct) =>
        (await _store.GetAsync(id, ct).ConfigureAwait(false)).TryGetValue(out var provider, out _) &&
        provider.Enabled && provider.Kind == IdentityProviderKind.Oidc && provider.Oidc is not null ? provider : null;

    private async Task<Result<string>> RedeemCodeAsync(IdentityProvider provider, OidcMetadata endpoints, OidcState pending, string code, CancellationToken ct)
    {
        var settings = provider.Oidc!;
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = pending.CallbackUrl,
            ["client_id"] = settings.ClientId,
            ["code_verifier"] = pending.CodeVerifier,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoints.TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (settings.ConfidentialClient)
        {
            // client_secret_basic (RFC 6749 §2.3.1): both parts form-urlencoded before the base64.
            var secret = await _store.UseSecretAsync(provider, "oidc-token", s =>
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(settings.ClientId) + ":" + Uri.EscapeDataString(s))), ct).ConfigureAwait(false);
            if (!secret.TryGetValue(out var basic, out var secretError))
            {
                return secretError;
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        }

        try
        {
            using var response = await _http.Client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Failed(provider.Id, "identity.oidc.provider_error", "token endpoint " + (int)response.StatusCode);
                return IdentityErrors.OidcProviderError();
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("id_token", out var idToken) && idToken.ValueKind == JsonValueKind.String && idToken.GetString() is { Length: > 0 } value)
            {
                return value;
            }

            Failed(provider.Id, "identity.oidc.provider_error", "no id_token");
            return IdentityErrors.OidcProviderError();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Failed(provider.Id, "identity.oidc.provider_error", "token endpoint unreachable");
            return IdentityErrors.OidcProviderError();
        }
    }

    internal async Task<Result<JsonWebToken>> ValidateIdTokenAsync(IdentityProvider provider, OidcMetadata endpoints, string idToken, string nonce, CancellationToken ct)
    {
        var settings = provider.Oidc!;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var keys = await GetKeysAsync(provider, endpoints, refresh: attempt > 0, ct).ConfigureAwait(false);
            if (!keys.TryGetValue(out var signingKeys, out var keysError))
            {
                return keysError;
            }

            var now = _clock.GetUtcNow().UtcDateTime;
            var parameters = new TokenValidationParameters
            {
                ValidIssuer = endpoints.Issuer,
                ValidateIssuer = true,
                ValidAudience = settings.ClientId,
                ValidateAudience = true,
                ValidAlgorithms = _algorithms,
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                IssuerSigningKeys = signingKeys,
                ValidateIssuerSigningKey = false,
                ClockSkew = TimeSpan.FromSeconds(30),
                ValidateLifetime = true,
                LifetimeValidator = (notBefore, expires, _, p) =>
                    expires.HasValue && now <= expires.Value + p.ClockSkew && (!notBefore.HasValue || now >= notBefore.Value - p.ClockSkew),
            };

            TokenValidationResult result;
            try
            {
                result = await _handler.ValidateTokenAsync(idToken, parameters).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ArgumentException or SecurityTokenException)
            {
                Failed(provider.Id, "identity.oidc.token_invalid", "malformed");
                return IdentityErrors.OidcTokenInvalid();
            }

            if (!result.IsValid)
            {
                // A key rotated at the IdP: fetch the JWKS once more (at most every 30 s) before refusing.
                if (attempt == 0 && result.Exception is SecurityTokenSignatureKeyNotFoundException)
                {
                    continue;
                }

                Failed(provider.Id, "identity.oidc.token_invalid", result.Exception?.GetType().Name ?? "invalid");
                return IdentityErrors.OidcTokenInvalid();
            }

            var token = (JsonWebToken)result.SecurityToken;
            var audiences = token.Audiences.ToList();
            var nonceOk = token.TryGetClaim("nonce", out var nonceClaim) &&
                CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(nonceClaim.Value), Encoding.UTF8.GetBytes(nonce));
            var azpOk = audiences.Count <= 1
                ? !token.TryGetClaim("azp", out var single) || single.Value == settings.ClientId
                : token.TryGetClaim("azp", out var azp) && azp.Value == settings.ClientId;
            if (!nonceOk || !azpOk || string.IsNullOrEmpty(token.Subject) || token.Subject.Length > 255)
            {
                Failed(provider.Id, "identity.oidc.token_invalid", !nonceOk ? "nonce" : !azpOk ? "azp" : "sub");
                return IdentityErrors.OidcTokenInvalid();
            }

            return token;
        }

        return IdentityErrors.OidcTokenInvalid();
    }

    // Claim mapping (spec IDN §9, IDN-U-044, IDN-U-045): the first login claim that is a valid login (rule U1) wins.
    internal static ExternalAccount? MapClaims(OidcProviderSettings settings, JsonWebToken token)
    {
        var claims = settings.EffectiveClaims;
        string? login = null;
        foreach (var name in claims.Login)
        {
            if (token.TryGetPayloadValue<string>(name, out var value) && !string.IsNullOrWhiteSpace(value) && LoginPattern().IsMatch(value.Trim()))
            {
                login = value.Trim();
                break;
            }
        }

        if (login is null)
        {
            return null;
        }

        var groups = new List<string>();
        if (claims.Groups is { } groupsClaim)
        {
            if (token.TryGetPayloadValue<string[]>(groupsClaim, out var many) && many is not null)
            {
                groups.AddRange(many.Where(g => !string.IsNullOrEmpty(g)));
            }
            else if (token.TryGetPayloadValue<string>(groupsClaim, out var one) && !string.IsNullOrEmpty(one))
            {
                groups.Add(one);
            }
        }

        return new ExternalAccount(
            token.Subject,
            login,
            Claim(token, claims.DisplayName),
            Claim(token, claims.Email),
            Claim(token, "phone_number"),
            Claim(token, "locale"),
            groups,
            !HasMoreGroups(token, claims.Groups));
    }

    // Microsoft Entra ID leaves the groups out of the token when they are too many, and says so (OpenID Connect Core §5.6.2, "hasgroups").
    private static bool HasMoreGroups(JsonWebToken token, string? groupsClaim) =>
        groupsClaim is not null
        && (token.TryGetPayloadValue<bool>("hasgroups", out var has) && has
            || (token.TryGetPayloadValue<JsonElement>("_claim_names", out var names) && names.ValueKind == JsonValueKind.Object && names.TryGetProperty(groupsClaim, out _)));

    [GeneratedRegex("^[A-Za-z0-9._@-]{2,64}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex LoginPattern();

    private static string? Claim(JsonWebToken token, string name) =>
        token.TryGetPayloadValue<string>(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private async Task<Result<OidcMetadata>> GetMetadataAsync(IdentityProvider provider, CancellationToken ct)
    {
        var settings = provider.Oidc!;
        var key = provider.Id + "|" + settings.Issuer;
        var now = _clock.GetUtcNow();
        if (_metadata.TryGetValue(key, out var cached) && now - cached.FetchedAt < MetadataLifetime)
        {
            return cached.Metadata;
        }

        var document = await GetJsonAsync(provider, DiscoveryUrl(settings).AbsoluteUri, ct).ConfigureAwait(false);
        if (!document.TryGetValue(out var json, out var error))
        {
            return error;
        }

        using (json)
        {
            if (Metadata(settings, json.RootElement) is not { } metadata)
            {
                // A discovery document for another issuer (mix-up) or with insecure endpoints is refused.
                Failed(provider.Id, "identity.oidc.provider_error", "discovery");
                return IdentityErrors.OidcProviderError();
            }

            _metadata[key] = (metadata, now);
            return metadata;
        }
    }

    internal static Uri DiscoveryUrl(OidcProviderSettings settings) => new(settings.Issuer.TrimEnd('/') + "/.well-known/openid-configuration");

    /// <summary>The endpoints of a discovery document, or <see langword="null"/> when it is for another issuer or has an endpoint that is not allowed.</summary>
    internal static OidcMetadata? Metadata(OidcProviderSettings settings, JsonElement root)
    {
        string? Text(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var declared = Text("issuer");
        return declared is not null && string.Equals(declared.TrimEnd('/'), settings.Issuer.TrimEnd('/'), StringComparison.Ordinal)
            && TryEndpoint(settings, Text("authorization_endpoint"), out var authorize)
            && TryEndpoint(settings, Text("token_endpoint"), out var token)
            && TryEndpoint(settings, Text("jwks_uri"), out var jwks)
            ? new OidcMetadata(declared, authorize, token, jwks) : null;
    }

    /// <summary>Asymmetric signing keys only: a symmetric ("oct") key would let anyone knowing it forge tokens.</summary>
    /// <exception cref="ArgumentException">Not a key set.</exception>
    internal static SecurityKey[] SigningKeys(JsonElement keySet) =>
        [.. new JsonWebKeySet(keySet.GetRawText()).Keys.Where(k => k.Kty is JsonWebAlgorithmsKeyTypes.RSA or JsonWebAlgorithmsKeyTypes.EllipticCurve && k.Use is null or "sig")];

    private static bool TryEndpoint(OidcProviderSettings settings, string? value, out Uri uri)
    {
        uri = null!;
        return Uri.TryCreate(value, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttps || (parsed.Scheme == Uri.UriSchemeHttp && settings.AllowInsecureHttp)) &&
            string.IsNullOrEmpty(parsed.UserInfo) && (uri = parsed) is not null;
    }

    private async Task<Result<SecurityKey[]>> GetKeysAsync(IdentityProvider provider, OidcMetadata endpoints, bool refresh, CancellationToken ct)
    {
        var key = endpoints.JwksUri.ToString();
        var now = _clock.GetUtcNow();
        if (_keys.TryGetValue(key, out var cached) &&
            (refresh ? now - cached.FetchedAt < KeysRefreshInterval : now - cached.FetchedAt < MetadataLifetime))
        {
            return cached.Keys;
        }

        var document = await GetJsonAsync(provider, key, ct).ConfigureAwait(false);
        if (!document.TryGetValue(out var json, out var error))
        {
            return error;
        }

        using (json)
        {
            try
            {
                var keys = SigningKeys(json.RootElement);
                _keys[key] = (keys, now);
                return keys;
            }
            catch (ArgumentException)
            {
                Failed(provider.Id, "identity.oidc.provider_error", "jwks");
                return IdentityErrors.OidcProviderError();
            }
        }
    }

    private async Task<Result<JsonDocument>> GetJsonAsync(IdentityProvider provider, string url, CancellationToken ct)
    {
        try
        {
            using var response = await _http.Client.GetAsync(new Uri(url), ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Failed(provider.Id, "identity.oidc.provider_error", "GET " + (int)response.StatusCode);
                return IdentityErrors.OidcProviderError();
            }

            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or UriFormatException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Failed(provider.Id, "identity.oidc.provider_error", "unreachable");
            return IdentityErrors.OidcProviderError();
        }
    }

    private void Failed(Guid providerId, string code, string reason)
    {
        if (_logger is not null)
        {
            IdentityLog.OidcSignInFailed(_logger, providerId, code, reason);
        }
    }

    private static void Append(StringBuilder query, string name, string value)
    {
        if (query.Length > 0)
        {
            query.Append('&');
        }

        query.Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
    }

    private static string AppendQuery(string redirect, string name, string value) =>
        redirect + (redirect.Contains('?', StringComparison.Ordinal) ? "&" : "?") + Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(value);
}
