using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shouldly;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.SignIn;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>Sign-in of the staff with the company's provider (spec LPT §4).</summary>
public sealed class StaffSignInTests(PortalDatabase database)
{
    [Fact]
    public async Task LPT_U_081_Staff_signs_in_with_the_provider_and_has_no_rights_until_somebody_gives_them()
    {
        using var provider = new Provider();
        await using var portal = await StartAsync(provider);

        // The person named in the settings becomes the first administrator, once.
        using var first = portal.Browser();
        (await SignInAsync(first, provider, "sub-first", ["pwd", "mfa"])).ShouldBe("/staff");
        (await first.StatusAsync(HttpMethod.Get, "audit")).ShouldBe(HttpStatusCode.OK);

        using var second = portal.Browser();
        (await SignInAsync(second, provider, "sub-second", ["mfa"])).ShouldBe("/staff");
        (await second.StageAsync()).ShouldBe("complete");
        (await second.StatusAsync(HttpMethod.Get, "organisations")).ShouldBe(HttpStatusCode.Forbidden);

        var staff = (await first.JsonAsync(HttpMethod.Get, "users?staff=true")).EnumerateArray().ToList();
        staff.Count.ShouldBe(2);
        var id = staff.Single(u => u.GetProperty("roles").GetArrayLength() == 0).GetProperty("id").GetGuid();
        await first.JsonAsync(HttpMethod.Put, $"users/{id}", new { displayName = "Second", language = "fr", roles = new[] { Roles.StaffSales }, disabled = false });
        (await second.StatusAsync(HttpMethod.Get, "organisations")).ShouldBe(HttpStatusCode.OK);

        // The same person again is the same account; a disabled one is refused.
        using var again = portal.Browser();
        (await SignInAsync(again, provider, "sub-second", ["mfa"])).ShouldBe("/staff");
        (await portal.WithDbAsync(db => db.Users.CountAsync(PortalHarness.Ct))).ShouldBe(2);
        await first.JsonAsync(HttpMethod.Put, $"users/{id}", new { displayName = "Second", language = "fr", roles = new[] { Roles.StaffSales }, disabled = true });
        using var disabled = portal.Browser();
        (await SignInAsync(disabled, provider, "sub-second", ["mfa"])).ShouldBe(StaffSignIn.RefusedPage);
        (await disabled.StageAsync()).ShouldBe("none");
    }

    [Fact]
    public async Task LPT_U_082_Staff_is_refused_without_a_second_factor_or_with_an_answer_that_is_not_the_provider_s()
    {
        using var provider = new Provider();
        await using var portal = await StartAsync(provider);
        async Task RefusedAsync(Func<Browser, Task<string?>> signIn)
        {
            using var browser = portal.Browser();
            (await signIn(browser)).ShouldBe(StaffSignIn.RefusedPage);
            (await browser.StageAsync()).ShouldBe("none");
        }

        await RefusedAsync(b => SignInAsync(b, provider, "sub-first", ["pwd"]));
        await RefusedAsync(b => SignInAsync(b, provider, "sub-first", []));
        await RefusedAsync(b => SignInAsync(b, provider, "sub-first", ["mfa"], nonce: "another"));
        await RefusedAsync(b => SignInAsync(b, provider, "sub-first", ["mfa"], audience: "another-client"));
        await RefusedAsync(b => SignInAsync(b, provider, "sub-first", ["mfa"], issuer: "https://other.example.com"));
        using (var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            await RefusedAsync(b => SignInAsync(b, provider, "sub-first", ["mfa"], key: stranger));
        }

        // An answer to a question that this browser did not ask.
        using var other = portal.Browser();
        var question = await AskAsync(other);
        await RefusedAsync(b => AnswerAsync(b, provider.Answer("sub-first", ["mfa"], question["nonce"]), question["state"]));
        (await portal.WithDbAsync(db => db.Users.CountAsync(PortalHarness.Ct))).ShouldBe(0);
    }

    private Task<PortalHarness> StartAsync(Provider provider) => PortalHarness.StartAsync(
        database,
        new()
        {
            ["Portal:StaffSignIn:Authority"] = Provider.Issuer,
            ["Portal:StaffSignIn:ClientId"] = Provider.Client,
            ["Portal:StaffSignIn:ClientSecret"] = "made-for-the-test",
            ["Portal:StaffSignIn:FirstAdministrator"] = "sub-first",
        },
        services => services.Configure<OpenIdConnectOptions>(StaffSignIn.Name, options => options.BackchannelHttpHandler = provider));

    private static async Task<string?> SignInAsync(
        Browser browser, Provider provider, string subject, string[] methods, string? nonce = null, string? audience = null, string? issuer = null, ECDsa? key = null)
    {
        var question = await AskAsync(browser);
        return await AnswerAsync(browser, provider.Answer(subject, methods, nonce ?? question["nonce"], audience, issuer, key), question["state"]);
    }

    private static async Task<Dictionary<string, string>> AskAsync(Browser browser)
    {
        using var response = await browser.SendAsync(HttpMethod.Get, "session/staff");
        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var question = QueryHelpers.ParseQuery(response.Headers.Location!.Query).ToDictionary(p => p.Key, p => p.Value.ToString());
        response.Headers.Location.ToString().ShouldStartWith(Provider.Issuer + "/authorize?");
        question["code_challenge_method"].ShouldBe("S256");
        question["redirect_uri"].ShouldBe(PortalHarness.Address + "/api/v1/session/staff/callback");
        return question;
    }

    private static async Task<string?> AnswerAsync(Browser browser, string code, string state)
    {
        using var response = await browser.SendAsync(HttpMethod.Get, $"session/staff/callback?code={code}&state={Uri.EscapeDataString(state)}");
        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        return response.Headers.Location?.ToString();
    }

    /// <summary>An OpenID Connect provider: its settings, its keys and one token for each code.</summary>
    private sealed class Provider : HttpMessageHandler
    {
        public const string Issuer = "https://sign-in.example.com";
        public const string Client = "portal";
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly Dictionary<string, string> _tokens = [];

        public string Answer(string subject, string[] methods, string nonce, string? audience = null, string? issuer = null, ECDsa? key = null)
        {
            var now = TimeProvider.System.GetUtcNow().UtcDateTime;
            var code = Guid.NewGuid().ToString("N");
            _tokens[code] = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer ?? Issuer,
                Audience = audience ?? Client,
                IssuedAt = now,
                NotBefore = now,
                Expires = now.AddMinutes(5),
                Claims = new Dictionary<string, object> { ["sub"] = subject, ["name"] = subject, ["nonce"] = nonce, ["amr"] = methods },
                SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(key ?? _key) { KeyId = "k1" }, SecurityAlgorithms.EcdsaSha256),
            });
            return code;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var point = _key.ExportParameters(includePrivateParameters: false).Q;
            object? answer = request.RequestUri!.AbsolutePath switch
            {
                "/.well-known/openid-configuration" => new
                {
                    issuer = Issuer,
                    authorization_endpoint = Issuer + "/authorize",
                    token_endpoint = Issuer + "/token",
                    jwks_uri = Issuer + "/keys",
                },
                "/keys" => new { keys = new[] { new { kty = "EC", crv = "P-256", kid = "k1", use = "sig", x = Base64UrlEncoder.Encode(point.X), y = Base64UrlEncoder.Encode(point.Y) } } },
                "/token" => new { token_type = "Bearer", access_token = "unused", expires_in = 60, id_token = _tokens[await CodeAsync(request, cancellationToken)] },
                _ => null,
            };
            return answer is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage { Content = JsonContent.Create(answer) };
        }

        protected override void Dispose(bool disposing)
        {
            _key.Dispose();
            base.Dispose(disposing);
        }

        private static async Task<string> CodeAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = QueryHelpers.ParseQuery(Encoding.UTF8.GetString(await request.Content!.ReadAsByteArrayAsync(ct)));
            form["code_verifier"].ToString().ShouldNotBeEmpty();
            return form["code"].ToString();
        }
    }
}
