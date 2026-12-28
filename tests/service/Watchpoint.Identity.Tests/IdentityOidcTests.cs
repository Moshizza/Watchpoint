using System.Net;
using Microsoft.IdentityModel.Tokens;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Oidc;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Identity.Tests;

/// <summary>T3.07: OpenID Connect sign-in (spec IDN §9), IDN-U-041…IDN-U-048.</summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed class IdentityOidcTests : IDisposable
{
    private const string Issuer = "https://idp.example.com/realms/corp";
    private const string ClientId = "watchpoint";
    private const string Callback = "https://node.example.com/api/v1/auth/oidc/callback";
    private const string DesktopRedirect = "http://127.0.0.1:49152/callback";
    private static readonly ChangeContext _system = new(null, "test");
    private static readonly ClientContext _desktop = new(ClientKind.Desktop, "inst-1", RemoteIp: IPAddress.Parse("10.1.2.3"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestIdentityHarness _h = new();
    private readonly FakeIdentityProvider _idp;
    private readonly OidcSignInService _oidc;

    public IdentityOidcTests()
    {
        _idp = new FakeIdentityProvider(Issuer, ClientId, () => _h.Clock.GetUtcNow());
        _oidc = new OidcSignInService(_h.Providers, _h.Provisioner, _h.CreateAuthService(), new OidcStateStore(_h.Clock), new OidcHttp(_idp), _h.Clock);
    }

    public void Dispose()
    {
        _idp.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task IDN_U_041_Start_creates_state_nonce_and_PKCE_S256_and_redirects_to_the_IdP()
    {
        var provider = await ProviderAsync();
        var url = (await _oidc.StartAsync(new OidcStartRequest(provider.Id, _desktop, DesktopRedirect, Callback), Ct)).Value;

        url.GetLeftPart(UriPartial.Path).ShouldBe(Issuer + "/protocol/openid-connect/auth");
        var q = FakeIdentityProvider.Query(url);
        q["kc_idp_hint"].ShouldBe("corp");    // the endpoint's own query is kept
        q["response_type"].ShouldBe("code");
        q["client_id"].ShouldBe(ClientId);
        q["redirect_uri"].ShouldBe(Callback);
        q["scope"].ShouldBe("openid profile email");
        q["code_challenge_method"].ShouldBe("S256");
        q["state"].Length.ShouldBe(43);
        q["nonce"].Length.ShouldBe(43);
        q["code_challenge"].Length.ShouldBe(43);

        // Fresh values every time.
        var other = FakeIdentityProvider.Query((await _oidc.StartAsync(new OidcStartRequest(provider.Id, _desktop, DesktopRedirect, Callback), Ct)).Value);
        other["state"].ShouldNotBe(q["state"]);
        other["nonce"].ShouldNotBe(q["nonce"]);
        other["code_challenge"].ShouldNotBe(q["code_challenge"]);

        // The verifier only travels to the token endpoint, and it matches the challenge (checked by the fake IdP).
        var code = _idp.Authorize(url, Claims("jdoe"));
        var redirect = (await _oidc.CallbackAsync(code, q["state"], null, Ct)).Value;
        redirect.ShouldStartWith(DesktopRedirect + "?exchangeCode=");
        var tokenRequest = _idp.TokenRequests.ShouldHaveSingleItem();
        tokenRequest["code_verifier"].Length.ShouldBe(43);
        OidcStateStore.Challenge(tokenRequest["code_verifier"]).ShouldBe(q["code_challenge"]);
        url.ToString().ShouldNotContain(tokenRequest["code_verifier"]);

        // A configured callback URL wins over the one derived from the request.
        var fixedCallback = await ProviderAsync(settings: Settings() with { CallbackUrl = "https://wp.corp.example/api/v1/auth/oidc/callback" });
        FakeIdentityProvider.Query((await _oidc.StartAsync(new OidcStartRequest(fixedCallback.Id, _desktop, DesktopRedirect, Callback), Ct)).Value)["redirect_uri"]
            .ShouldBe("https://wp.corp.example/api/v1/auth/oidc/callback");

        // Unknown or disabled providers are not found; an LDAP provider is not an OIDC provider.
        (await _oidc.StartAsync(new OidcStartRequest(Guid.NewGuid(), _desktop, DesktopRedirect, Callback), Ct)).Error.Code.Value.ShouldBe("identity.provider.not_found");
        var disabled = await ProviderAsync(enabled: false);
        (await _oidc.StartAsync(new OidcStartRequest(disabled.Id, _desktop, DesktopRedirect, Callback), Ct)).Error.Code.Value.ShouldBe("identity.provider.not_found");
        (await _oidc.ListProvidersAsync(Ct)).Select(p => p.Id).ShouldBe([provider.Id, fixedCallback.Id], ignoreOrder: true);

        // A discovery document that declares another issuer (mix-up) is refused.
        _idp.DeclaredIssuer = "https://idp.example.com/realms/other";
        var mixup = await ProviderAsync();
        (await _oidc.StartAsync(new OidcStartRequest(mixup.Id, _desktop, DesktopRedirect, Callback), Ct)).Error.Code.Value.ShouldBe("identity.oidc.provider_error");
    }

    [Fact]
    public async Task IDN_U_042_Callback_state_is_single_use_and_expires()
    {
        var provider = await ProviderAsync();
        var url = await StartAsync(provider);
        var state = FakeIdentityProvider.Query(url)["state"];
        var code = _idp.Authorize(url, Claims("jdoe"));

        (await _oidc.CallbackAsync(code, state, null, Ct)).Value.ShouldContain("exchangeCode=");
        (await _oidc.CallbackAsync(code, state, null, Ct)).Error.Code.Value.ShouldBe("identity.oidc.state_invalid");
        (await _oidc.CallbackAsync(code, "forged-state", null, Ct)).Error.Code.Value.ShouldBe("identity.oidc.state_invalid");
        (await _oidc.CallbackAsync(code, null, null, Ct)).Error.Code.Value.ShouldBe("identity.oidc.state_invalid");

        // 10 minutes.
        var late = await StartAsync(provider);
        _h.Clock.Advance(OidcStateStore.StateLifetime + TimeSpan.FromSeconds(1));
        (await _oidc.CallbackAsync(_idp.Authorize(late, Claims("jdoe")), FakeIdentityProvider.Query(late)["state"], null, Ct)).Error.Code.Value.ShouldBe("identity.oidc.state_invalid");

        // An IdP error goes back to the client as an error code, and consumes the state.
        var denied = await StartAsync(provider);
        var deniedState = FakeIdentityProvider.Query(denied)["state"];
        (await _oidc.CallbackAsync(null, deniedState, "access_denied", Ct)).Value.ShouldBe(DesktopRedirect + "?error=identity.oidc.provider_error");
        (await _oidc.CallbackAsync(_idp.Authorize(denied, Claims("jdoe")), deniedState, null, Ct)).Error.Code.Value.ShouldBe("identity.oidc.state_invalid");

        // A code the IdP does not know (or redeemed twice) is a provider error.
        var replay = await StartAsync(provider);
        (await _oidc.CallbackAsync("not-a-code", FakeIdentityProvider.Query(replay)["state"], null, Ct)).Value.ShouldEndWith("error=identity.oidc.provider_error");
    }

    [Fact]
    public async Task IDN_U_043_ID_token_is_validated_signature_iss_aud_nonce_exp()
    {
        var provider = await ProviderAsync();
        var attacker = FakeIdentityProvider.NewKey("key-1");

        // Each tampering is refused without detail.
        var cases = new (string Name, Action<SecurityTokenDescriptor> Tamper)[]
        {
            ("signature", d => d.SigningCredentials = new SigningCredentials(attacker, SecurityAlgorithms.RsaSha256)),
            ("issuer", d => d.Issuer = "https://evil.example.com"),
            ("audience", d => d.Audience = "another-client"),
            ("nonce", d => d.Claims["nonce"] = "replayed-nonce"),
            ("expired", d => { d.Expires = _h.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1); d.NotBefore = d.IssuedAt = d.Expires.Value.AddMinutes(-5); }),
            ("not yet valid", d => d.NotBefore = _h.Clock.GetUtcNow().UtcDateTime.AddMinutes(5)),
            ("hmac", d => d.SigningCredentials = new SigningCredentials(new SymmetricSecurityKey("a-shared-secret-of-32-bytes-long"u8.ToArray()) { KeyId = "symmetric" }, SecurityAlgorithms.HmacSha256)),
            ("azp", d => { d.Audience = null; d.Claims["aud"] = new[] { ClientId, "other" }; d.Claims["azp"] = "other"; }),
        };
        foreach (var (name, tamper) in cases)
        {
            var url = await StartAsync(provider);
            var redirect = (await _oidc.CallbackAsync(_idp.Authorize(url, Claims("jdoe"), tamper), FakeIdentityProvider.Query(url)["state"], null, Ct)).Value;
            redirect.ShouldBe(DesktopRedirect + "?error=identity.oidc.token_invalid", name);
        }

        // alg "none" (unsigned).
        var noneToken = Base64UrlEncoder.Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + Base64UrlEncoder.Encode($"{{\"iss\":\"{Issuer}\",\"aud\":\"{ClientId}\",\"sub\":\"x\"}}") + ".";
        var none = await _oidc.ValidateIdTokenAsync(provider, new OidcMetadata(Issuer, new Uri(Issuer), new Uri(Issuer), new Uri(Issuer + "/protocol/openid-connect/certs")), noneToken, "n", Ct);
        none.Error.Code.Value.ShouldBe("identity.oidc.token_invalid");

        // 30 s of clock skew are accepted.
        var skew = await StartAsync(provider);
        (await _oidc.CallbackAsync(_idp.Authorize(skew, Claims("jdoe"), d => d.Expires = _h.Clock.GetUtcNow().UtcDateTime.AddSeconds(-20)), FakeIdentityProvider.Query(skew)["state"], null, Ct))
            .Value.ShouldContain("exchangeCode=");
        _h.UserDirectory.FindByLogin("jdoe").IsSuccess.ShouldBeTrue();

        // A key rotated at the IdP: the JWKS is fetched again for the unknown kid (at most every 30 s).
        var before = _idp.JwksRequests;
        _idp.SigningKey = FakeIdentityProvider.NewKey("key-2");
        _h.Clock.Advance(OidcSignInService.KeysRefreshInterval);
        var rotated = await StartAsync(provider);
        (await _oidc.CallbackAsync(_idp.Authorize(rotated, Claims("jdoe")), FakeIdentityProvider.Query(rotated)["state"], null, Ct)).Value.ShouldContain("exchangeCode=");
        _idp.JwksRequests.ShouldBe(before + 1);
    }

    [Fact]
    public async Task IDN_U_044_Claim_mapping_is_configurable()
    {
        var byUsername = await ProviderAsync();
        var signed = await SignInAsync(byUsername, Claims("jdoe", email: "john.doe@corp.example", name: "John Doe"));
        signed.User.Login.ShouldBe("jdoe");
        signed.User.DisplayName.ShouldBe("John Doe");
        signed.User.Email.ShouldBe("john.doe@corp.example");
        signed.User.AuthSource.ShouldBe(AuthSource.Oidc);
        signed.User.ExternalId.ShouldBe("sub-jdoe");
        signed.User.ExternalProvider.ShouldBe(byUsername.Id.ToString());

        // Login from e-mail, display name from another claim.
        var byEmail = await ProviderAsync(settings: Settings() with { Claims = new OidcClaimMap(["email"], DisplayName: "given_name") });
        var second = await SignInAsync(byEmail, new Dictionary<string, object> { ["sub"] = "sub-asmith", ["email"] = "alice@corp.example", ["given_name"] = "Alice", ["preferred_username"] = "asmith" });
        second.User.Login.ShouldBe("alice@corp.example");
        second.User.DisplayName.ShouldBe("Alice");

        // A claim that is not a valid login (rule U1) falls through to the next one; none → token refused.
        var third = await SignInAsync(byUsername, new Dictionary<string, object> { ["sub"] = "sub-bob", ["preferred_username"] = "Bob Martin", ["email"] = "bob@corp.example" });
        third.User.Login.ShouldBe("bob@corp.example");
        var url = await StartAsync(byUsername);
        (await _oidc.CallbackAsync(_idp.Authorize(url, new Dictionary<string, object> { ["sub"] = "sub-x", ["preferred_username"] = "no spaces allowed" }), FakeIdentityProvider.Query(url)["state"], null, Ct))
            .Value.ShouldEndWith("error=identity.oidc.token_invalid");

        // The same subject keeps its account even when its login claim changes; another provider's account is not taken over.
        (await SignInAsync(byUsername, Claims("john.doe", name: "John D."))).User.Id.ShouldBe(signed.User.Id);
        var local = (await _h.UserDirectory.CreateAsync(new NewUser("carol", "Carol"), "Kestrel-Harbor-42!", _system, Ct)).Value;
        var conflict = await StartAsync(byUsername);
        (await _oidc.CallbackAsync(_idp.Authorize(conflict, Claims("carol")), FakeIdentityProvider.Query(conflict)["state"], null, Ct))
            .Value.ShouldEndWith("error=identity.external.account_conflict");
        _h.UserDirectory.Get(local).Value.AuthSource.ShouldBe(AuthSource.Local);
    }

    [Fact]
    public async Task IDN_U_045_Groups_claim_drives_the_mappings()
    {
        var template = (await _h.UserDirectory.CreateAsync(new NewUser("tpl-supervisors", "Supervisors", Kind: UserKind.Template), null, _system, Ct)).Value;
        var groupA = UserGroupId.New();
        var groupB = UserGroupId.New();
        var provider = await ProviderAsync(
            settings: Settings() with { Claims = OidcClaimMap.Default with { Groups = "groups" } },
            mappings: [new DirectoryGroupMapping("/watchpoint/supervisors", template, [groupA]), new DirectoryGroupMapping("/watchpoint/night", null, [groupB])]);

        var claims = Claims("jdoe");
        claims["groups"] = new[] { "/watchpoint/supervisors", "/other" };
        var signed = await SignInAsync(provider, claims);
        var request = _h.MappingTarget.Requests.ShouldHaveSingleItem();
        request.User.ShouldBe(signed.User.Id);
        request.TemplateUser.ShouldBe(template);
        request.TemplateGroup.ShouldBe("/watchpoint/supervisors");
        request.AddToGroups.ShouldBe([groupA]);

        // Group values are compared exactly; a single string claim counts as one group.
        claims["groups"] = "/watchpoint/night";
        await SignInAsync(provider, claims);
        var next = _h.MappingTarget.Requests.Last();
        next.TemplateUser.ShouldBeNull();
        next.AddToGroups.ShouldBe([groupB]);
        next.RemoveFromGroups.ShouldBe([groupA]);

        claims["groups"] = new[] { "/WATCHPOINT/NIGHT" };
        await SignInAsync(provider, claims);
        _h.MappingTarget.Requests.Last().RemoveFromGroups.ShouldBe([groupB]);
    }

    [Fact]
    public async Task IDN_U_193_A_token_that_says_there_are_more_groups_takes_nothing_away()
    {
        var group = UserGroupId.New();
        var provider = await ProviderAsync(
            settings: Settings() with { Claims = OidcClaimMap.Default with { Groups = "groups" } }, mappings: [new DirectoryGroupMapping("guards", null, [group])]);
        var claims = Claims("jdoe");
        claims["groups"] = new[] { "guards" };
        await SignInAsync(provider, claims);

        // Microsoft Entra ID, too many groups for the token.
        claims.Remove("groups");
        claims["_claim_names"] = new Dictionary<string, object> { ["groups"] = "src1" };
        await SignInAsync(provider, claims);
        _h.MappingTarget.Requests.Last().ShouldSatisfyAllConditions(r => r.GroupsComplete.ShouldBeFalse(), r => r.RemoveFromGroups.ShouldBeEmpty());

        claims.Remove("_claim_names");
        await SignInAsync(provider, claims);
        _h.MappingTarget.Requests.Last().RemoveFromGroups.ShouldBe([group]);
    }

    [Fact]
    public async Task IDN_U_046_Exchange_code_is_single_use_bound_to_the_client_and_lives_60_seconds()
    {
        var provider = await ProviderAsync();
        var exchange = await ExchangeCodeAsync(provider, Claims("jdoe"));

        // Another client instance (a stolen redirect, login CSRF) cannot use it — and burns it.
        (await _oidc.ExchangeAsync(exchange, new ClientContext(ClientKind.Desktop, "inst-2"), Ct)).Error.Code.Value.ShouldBe("identity.oidc.state_invalid");
        (await _oidc.ExchangeAsync(exchange, _desktop, Ct)).Error.Code.Value.ShouldBe("identity.oidc.state_invalid");

        var good = await ExchangeCodeAsync(provider, Claims("jdoe"));
        var signed = (await _oidc.ExchangeAsync(good, _desktop, Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
        (await _h.TokenService.ValidateAccessTokenAsync(signed.Tokens.AccessToken)).IsSuccess.ShouldBeTrue();
        _h.Audit.Of("identity.signedIn").Last().Details["method"].ShouldBe("oidc");
        (await _oidc.ExchangeAsync(good, _desktop, Ct)).Error.Code.Value.ShouldBe("identity.oidc.state_invalid");

        var late = await ExchangeCodeAsync(provider, Claims("jdoe"));
        _h.Clock.Advance(OidcStateStore.ExchangeLifetime + TimeSpan.FromSeconds(1));
        (await _oidc.ExchangeAsync(late, _desktop, Ct)).Error.Code.Value.ShouldBe("identity.oidc.state_invalid");

        // Steps 5–6 run at the callback and again at the exchange: a user disabled meanwhile is refused.
        var pending = await ExchangeCodeAsync(provider, Claims("jdoe"));
        var user = _h.UserDirectory.FindByLogin("jdoe").Value;
        (await _h.UserDirectory.UpdateAsync(user.Id, new UserUpdate(Enabled: false), user.Version, _system, Ct)).IsSuccess.ShouldBeTrue();
        (await _oidc.ExchangeAsync(pending, _desktop, Ct)).Error.Code.Value.ShouldBe("identity.signin.disabled");
        var refused = await StartAsync(provider);
        (await _oidc.CallbackAsync(_idp.Authorize(refused, Claims("jdoe")), FakeIdentityProvider.Query(refused)["state"], null, Ct))
            .Value.ShouldEndWith("error=identity.signin.disabled");
    }

    [Fact]
    public void IDN_U_047_Desktop_loopback_redirect_only_on_127_0_0_1_with_any_port()
    {
        foreach (var ok in new[] { "http://127.0.0.1:1/callback", "http://127.0.0.1:49152/callback", "http://127.0.0.1:65535/callback" })
        {
            OidcSignInService.IsAllowedRedirect(ClientKind.Desktop, ok).ShouldBeTrue(ok);
        }

        foreach (var bad in new[]
        {
            "http://localhost:49152/callback", "http://[::1]:49152/callback", "https://127.0.0.1:49152/callback", "http://127.0.0.2:49152/callback",
            "http://127.0.0.1/callback", "http://127.0.0.1:0/callback", "http://127.0.0.1:65536/callback", "http://127.0.0.1:49152/callback/x",
            "http://127.0.0.1:49152/callback?x=1", "http://127.0.0.1:49152/callback#f", "http://127.0.0.1:80@evil.com/callback",
            "http://127.0.0.1.evil.com:80/callback", "http://127.0.0.1:49152/Callback", "http://127.0.0.1:49152/callback\n", "watchpoint://auth/callback", "/app/web/auth/callback", "",
        })
        {
            OidcSignInService.IsAllowedRedirect(ClientKind.Desktop, bad).ShouldBeFalse(bad);
        }
    }

    [Fact]
    public async Task IDN_U_048_Mobile_custom_scheme_and_web_redirects_are_exact()
    {
        OidcSignInService.IsAllowedRedirect(ClientKind.Mobile, "watchpoint://auth/callback").ShouldBeTrue();
        foreach (var bad in new[] { "watchpoint://auth/callback/", "watchpoint://auth/callback?x", "watchpoint://evil/callback", "WATCHPOINT://auth/callback", "evil://auth/callback", "http://127.0.0.1:1/callback" })
        {
            OidcSignInService.IsAllowedRedirect(ClientKind.Mobile, bad).ShouldBeFalse(bad);
        }

        OidcSignInService.IsAllowedRedirect(ClientKind.Web, "/app/web/auth/callback").ShouldBeTrue();
        foreach (var bad in new[] { "/auth/callback", "//evil.com/app/web/auth/callback", "https://evil.com/auth/callback", "/app/web/auth/callback/../x", "/app/web/auth/callback?x" })
        {
            OidcSignInService.IsAllowedRedirect(ClientKind.Web, bad).ShouldBeFalse(bad);
        }

        OidcSignInService.IsAllowedRedirect(ClientKind.Api, "/app/web/auth/callback").ShouldBeFalse();

        var provider = await ProviderAsync();
        (await _oidc.StartAsync(new OidcStartRequest(provider.Id, new ClientContext(ClientKind.Mobile, "m-1"), "watchpoint://evil/callback", Callback), Ct))
            .Error.FieldErrors.ShouldHaveSingleItem().Path.ShouldBe("/redirect");
        (await _oidc.StartAsync(new OidcStartRequest(provider.Id, new ClientContext(ClientKind.Api, "a-1"), "/app/web/auth/callback", Callback), Ct))
            .Error.Code.Value.ShouldBe("identity.signin.client_not_allowed");

        // The mobile and web flows end at their own redirect.
        var mobile = new ClientContext(ClientKind.Mobile, "m-1");
        var url = (await _oidc.StartAsync(new OidcStartRequest(provider.Id, mobile, "watchpoint://auth/callback", Callback), Ct)).Value;
        (await _oidc.CallbackAsync(_idp.Authorize(url, Claims("jdoe")), FakeIdentityProvider.Query(url)["state"], null, Ct)).Value.ShouldStartWith("watchpoint://auth/callback?exchangeCode=");
        var web = new ClientContext(ClientKind.Web, "w-1");
        var webUrl = (await _oidc.StartAsync(new OidcStartRequest(provider.Id, web, "/app/web/auth/callback", Callback), Ct)).Value;
        (await _oidc.CallbackAsync(_idp.Authorize(webUrl, Claims("jdoe")), FakeIdentityProvider.Query(webUrl)["state"], null, Ct)).Value.ShouldStartWith("/app/web/auth/callback?exchangeCode=");
    }

    [Fact]
    public async Task IDN_U_049_Confidential_client_secret_is_read_from_the_vault_for_the_token_request()
    {
        var provider = (await _h.Providers.CreateAsync(new IdentityProviderDraft("Corp IdP", IdentityProviderKind.Oidc, Oidc: Settings() with { ConfidentialClient = true }),
            "client-Secret-1", _system, Ct)).Value;
        _idp.ClientSecret = "client-Secret-1";

        (await SignInAsync(provider, Claims("jdoe"))).User.Login.ShouldBe("jdoe");
        _h.Vault.Reads.ShouldContain(r => r.Purpose == "oidc-token" && r.Caller.EntityId == provider.Id);
        _idp.TokenRequests.ShouldAllBe(r => !r.ContainsKey("client_secret"));

        _idp.ClientSecret = "rotated-at-the-IdP";
        var url = await StartAsync(provider);
        (await _oidc.CallbackAsync(_idp.Authorize(url, Claims("jdoe")), FakeIdentityProvider.Query(url)["state"], null, Ct)).Value.ShouldEndWith("error=identity.oidc.provider_error");
    }

    private static OidcProviderSettings Settings() => new(Issuer, ClientId);

    private static Dictionary<string, object> Claims(string username, string? email = null, string? name = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = "sub-" + (username.Split('.')[0] == "john" ? "jdoe" : username), ["preferred_username"] = username };
        if (email is not null)
        {
            claims["email"] = email;
        }

        if (name is not null)
        {
            claims["name"] = name;
        }

        return claims;
    }

    private async Task<IdentityProvider> ProviderAsync(OidcProviderSettings? settings = null, IReadOnlyList<DirectoryGroupMapping>? mappings = null, bool enabled = true)
    {
        var created = await _h.Providers.CreateAsync(new IdentityProviderDraft("Corp IdP", IdentityProviderKind.Oidc, Enabled: enabled, Mappings: mappings, Oidc: settings ?? Settings()), null, _system, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? "" : string.Join(", ", created.Error.FieldErrors.Select(f => f.Path + " " + f.Code.Value)));
        return created.Value;
    }

    private async Task<Uri> StartAsync(IdentityProvider provider) =>
        (await _oidc.StartAsync(new OidcStartRequest(provider.Id, _desktop, DesktopRedirect, Callback), Ct)).Value;

    private async Task<string> ExchangeCodeAsync(IdentityProvider provider, Dictionary<string, object> claims)
    {
        var url = await StartAsync(provider);
        var redirect = (await _oidc.CallbackAsync(_idp.Authorize(url, claims), FakeIdentityProvider.Query(url)["state"], null, Ct)).Value;
        return FakeIdentityProvider.Query(new Uri(redirect))["exchangeCode"];
    }

    private async Task<SignInOutcome.Signed> SignInAsync(IdentityProvider provider, Dictionary<string, object> claims)
    {
        var code = await ExchangeCodeAsync(provider, claims);
        return (await _oidc.ExchangeAsync(code, _desktop, Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
    }
}
