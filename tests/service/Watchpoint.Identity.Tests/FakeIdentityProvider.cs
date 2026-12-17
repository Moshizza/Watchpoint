using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Watchpoint.Identity.Internal.Oidc;

namespace Watchpoint.Identity.Tests;

/// <summary>
/// A fake OpenID provider behind an <see cref="HttpMessageHandler"/>: discovery, JWKS and a token endpoint that checks the
/// code, the PKCE verifier (S256), the redirect URI and the client authentication, then returns an ID token.
/// </summary>
internal sealed class FakeIdentityProvider : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Grant> _codes = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _now;

    public FakeIdentityProvider(string issuer, string clientId, Func<DateTimeOffset> now)
    {
        Issuer = issuer;
        ClientId = clientId;
        _now = now;
        SigningKey = NewKey("key-1");
    }

    public string Issuer { get; set; }

    public string ClientId { get; }

    /// <summary>The issuer the discovery document declares (a mix-up test changes it).</summary>
    public string? DeclaredIssuer { get; set; }

    public RsaSecurityKey SigningKey { get; set; }

    public List<RsaSecurityKey> PublishedKeys { get; } = [];

    /// <summary>Expected client_secret_basic credentials, or null for a public client.</summary>
    public string? ClientSecret { get; set; }

    public int JwksRequests { get; private set; }

    public List<Dictionary<string, string>> TokenRequests { get; } = [];

    public static RsaSecurityKey NewKey(string kid) => new(RSA.Create(2048)) { KeyId = kid };

    /// <summary>Simulates the user signing in at the IdP: returns the code for the authorize URL the node built.</summary>
    public string Authorize(Uri authorizeUrl, Dictionary<string, object> claims, Action<SecurityTokenDescriptor>? tamper = null)
    {
        var query = Query(authorizeUrl);
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _codes[code] = new Grant(query["redirect_uri"], query["code_challenge"], query["nonce"], claims, tamper);
        return code;
    }

    public static Dictionary<string, string> Query(Uri url) =>
        url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));

    public string CreateIdToken(Dictionary<string, object> claims, string? nonce, Action<SecurityTokenDescriptor>? tamper = null)
    {
        var now = _now().UtcDateTime;
        var payload = new Dictionary<string, object>(claims);
        if (nonce is not null)
        {
            payload.TryAdd("nonce", nonce);
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = ClientId,
            Claims = payload,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256),
        };
        tamper?.Invoke(descriptor);
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        if (request.Method == HttpMethod.Get && url == Issuer.TrimEnd('/') + "/.well-known/openid-configuration")
        {
            return Json(new Dictionary<string, object>
            {
                ["issuer"] = DeclaredIssuer ?? Issuer,
                ["authorization_endpoint"] = Issuer + "/protocol/openid-connect/auth?kc_idp_hint=corp",
                ["token_endpoint"] = Issuer + "/protocol/openid-connect/token",
                ["jwks_uri"] = Issuer + "/protocol/openid-connect/certs",
            });
        }

        if (request.Method == HttpMethod.Get && url == Issuer + "/protocol/openid-connect/certs")
        {
            JwksRequests++;
            var keys = (PublishedKeys.Count > 0 ? PublishedKeys : [SigningKey])
                .Select(k =>
                {
                    var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(k.Rsa.ExportParameters(false)) { KeyId = k.KeyId });
                    return new Dictionary<string, object?> { ["kty"] = jwk.Kty, ["kid"] = jwk.Kid, ["use"] = "sig", ["n"] = jwk.N, ["e"] = jwk.E };
                })
                .Append(new Dictionary<string, object?> { ["kty"] = "oct", ["kid"] = "symmetric", ["k"] = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes("a-shared-secret-of-32-bytes-long")) })
                .ToList();
            return Json(new Dictionary<string, object> { ["keys"] = keys });
        }

        if (request.Method == HttpMethod.Post && url == Issuer + "/protocol/openid-connect/token")
        {
            var form = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('&')
                .Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0].Replace('+', ' ')), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
            TokenRequests.Add(form);
            if (ClientSecret is not null &&
                request.Headers.Authorization?.Parameter != Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(ClientId) + ":" + Uri.EscapeDataString(ClientSecret))))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (!_codes.TryRemove(form["code"], out var grant) || form["redirect_uri"] != grant.RedirectUri || form["client_id"] != ClientId ||
                OidcStateStore.Challenge(form["code_verifier"]) != grant.Challenge || form["grant_type"] != "authorization_code")
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"invalid_grant\"}") };
            }

            return Json(new Dictionary<string, object>
            {
                ["access_token"] = "opaque",
                ["token_type"] = "Bearer",
                ["id_token"] = CreateIdToken(grant.Claims, grant.Nonce, grant.Tamper),
            });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    private sealed record Grant(string RedirectUri, string Challenge, string Nonce, Dictionary<string, object> Claims, Action<SecurityTokenDescriptor>? Tamper);
}
