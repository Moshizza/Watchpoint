using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Tests.Support;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Xunit;
using static Watchpoint.Api.Tests.ProblemTests;

namespace Watchpoint.Api.Tests;

/// <summary>The refresh token of the web client in a cookie (spec WEB §4, IDN §6.3), over HTTP.</summary>
[Trait("layer", "U")]
[Trait("spec", "WEB")]
public sealed class WebSessionCookieTests
{
    private const string Refresh = "/api/v1/auth/refresh";
    private const string Token = "__Host-wp_rt";
    private const string Csrf = "__Host-wp_csrf";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<ApiHost> HostAsync(FakeAuthentication authentication) =>
        ApiHost.StartAsync(_ => { }, new Dictionary<string, string?> { ["Api:RateLimits:AnonymousBurst"] = "1000" },
            services: s => s.AddSingleton<IAuthenticationService>(authentication).AddSingleton(DispatchProxy.Create<IUserDirectory, NotUsed>()));

    [Fact]
    public async Task WEB_U_004_The_token_of_the_web_client_is_only_in_a_cookie_that_turns_with_each_refresh_and_goes_with_the_session()
    {
        var authentication = new FakeAuthentication();
        await using var host = await HostAsync(authentication);

        // Every way to be signed in, for the web client and for another one.
        foreach (var (path, body) in new (string, Func<string, object>)[]
        {
            ("/api/v1/auth/sign-in", kind => new { login = "jdoe", password = "p", clientKind = kind, clientInstanceId = "i" }),
            ("/api/v1/auth/mfa/verify", kind => new { mfaToken = "m", method = "totp", code = "1", clientKind = kind, clientInstanceId = "i" }),
            ("/api/v1/auth/mfa/enrol/totp/confirm", kind => new { enrolmentToken = "e", code = "1", clientKind = kind, clientInstanceId = "i" }),
            ("/api/v1/auth/change-password", kind => new { @new = "n", changeToken = kind }),
        })
        {
            using var web = await host.Client.PostAsJsonAsync(path, body("web"), Ct);
            web.StatusCode.ShouldBe(HttpStatusCode.OK, path);
            var cookies = Cookies(web);
            cookies.Keys.Order().ToArray().ShouldBe([Csrf, Token], path);
            Attributes(cookies[Token]).ShouldBe(["httponly", "path=/", "samesite=strict", "secure"], path);
            Attributes(cookies[Csrf]).ShouldBe(["path=/", "samesite=strict", "secure"], path);
            Value(cookies[Token]).ShouldBe(authentication.Current, path);
            var text = await web.Content.ReadAsStringAsync(Ct);
            text.Contains(authentication.Current, StringComparison.Ordinal).ShouldBeFalse(path);
            text.ShouldContain("access", Case.Sensitive, path);
            Value(cookies[Csrf]).ShouldNotContain(authentication.Current);

            using var desktop = await host.Client.PostAsJsonAsync(path, body("desktop"), Ct);
            Cookies(desktop).ShouldBeEmpty(path);
            (await desktop.Content.ReadAsStringAsync(Ct)).ShouldContain(authentication.Current, Case.Sensitive, path);
        }

        // A refresh takes the token from the cookie and gives the next one.
        var jar = await SignInAsync(host);
        var before = jar[Token];
        using (var refreshed = await RefreshAsync(host, jar))
        {
            refreshed.StatusCode.ShouldBe(HttpStatusCode.OK, await refreshed.Content.ReadAsStringAsync(Ct));
            authentication.Presented.ShouldBe(before);
            JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("refreshToken").ValueKind.ShouldBe(JsonValueKind.Null);
            var next = Cookies(refreshed).ToDictionary(c => c.Key, c => Value(c.Value));
            next[Token].ShouldNotBe(before);
            next[Csrf].ShouldNotBe(jar[Csrf]);
            jar = next;
        }

        // Another tab was first, or the node cannot look now: the cookie of the browser stays as it is.
        foreach (var (error, status) in new[] { (IdentityErrors.RefreshSuperseded(), HttpStatusCode.Conflict), (IdentityErrors.SessionsUnconfirmed(), HttpStatusCode.ServiceUnavailable) })
        {
            authentication.Refusal = error;
            using var refused = await RefreshAsync(host, jar);
            await ProblemOf(refused, status, error.Code.Value);
            Cookies(refused).ShouldBeEmpty();
        }

        // A session that was ended takes both cookies back, and so does the sign-out.
        authentication.Refusal = IdentityErrors.TokenRevoked();
        using (var revoked = await RefreshAsync(host, jar))
        {
            await ProblemOf(revoked, HttpStatusCode.Unauthorized, "identity.token.revoked");
            ShouldBeTaken(revoked);
        }

        using var signedIn = host.ClientFor(kind: ClientKind.Web);
        using (var signedOut = await signedIn.PostAsync("/api/v1/auth/sign-out", null, Ct))
        {
            signedOut.IsSuccessStatusCode.ShouldBeTrue();
            ShouldBeTaken(signedOut);
        }

        // The web client never names the token itself, and the cookie is not for another client.
        using var named = new HttpRequestMessage(HttpMethod.Post, Refresh) { Content = JsonContent.Create(new { refreshToken = "r", clientKind = "web", clientInstanceId = "i" }) };
        (await ProblemOf(await host.Client.SendAsync(named, Ct), HttpStatusCode.BadRequest, "common.validation.failed")).GetRawText().ShouldContain("/refreshToken");
        using var other = await RefreshAsync(host, jar, kind: "desktop");
        await ProblemOf(other, HttpStatusCode.BadRequest, "common.validation.failed");
    }

    [Fact]
    public async Task WEB_U_005_A_refresh_that_another_page_can_have_sent_is_refused()
    {
        var authentication = new FakeAuthentication();
        await using var host = await HostAsync(authentication);
        var jar = await SignInAsync(host);
        var other = await SignInAsync(host);

        foreach (var header in new[] { null, string.Empty, "x", jar[Csrf][..^1], other[Csrf], jar[Token] })
        {
            using var refused = await RefreshAsync(host, jar, header);
            await ProblemOf(refused, HttpStatusCode.Forbidden, "identity.csrf.invalid");
            Cookies(refused).ShouldBeEmpty("a page of somebody else cannot end the session either");
        }

        // The readable cookie alone proves nothing: it must fit the token.
        using (var planted = await RefreshAsync(host, new Dictionary<string, string> { [Token] = jar[Token], [Csrf] = "planted" }, "planted"))
        {
            await ProblemOf(planted, HttpStatusCode.Forbidden, "identity.csrf.invalid");
        }

        // What the browser says about the page that sends it.
        foreach (var site in new[] { "cross-site", "same-site", "none" })
        {
            using var refused = await RefreshAsync(host, jar, jar[Csrf], site: site);
            await ProblemOf(refused, HttpStatusCode.Forbidden, "identity.csrf.invalid");
        }

        using (var without = await RefreshAsync(host, []))
        {
            await ProblemOf(without, HttpStatusCode.Unauthorized, "identity.refresh.invalid");
        }

        authentication.Presented.ShouldBeNull("nothing refused here reached the session");
        (await RefreshAsync(host, jar, jar[Csrf], site: "same-origin")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task<Dictionary<string, string>> SignInAsync(ApiHost host)
    {
        using var signedIn = await host.Client.PostAsJsonAsync("/api/v1/auth/sign-in", new { login = "jdoe", password = "p", clientKind = "web", clientInstanceId = "i" }, Ct);
        return Cookies(signedIn).ToDictionary(c => c.Key, c => Value(c.Value));
    }

    private static Task<HttpResponseMessage> RefreshAsync(ApiHost host, Dictionary<string, string> jar) => RefreshAsync(host, jar, jar.GetValueOrDefault(Csrf));

    private static Task<HttpResponseMessage> RefreshAsync(ApiHost host, Dictionary<string, string> jar, string? csrf = null, string kind = "web", string? site = null) =>
        SendAsync(host, HttpMethod.Post, Refresh, jar, new { clientKind = kind, clientInstanceId = "i" }, csrf, site);

    private static async Task<HttpResponseMessage> SendAsync(ApiHost host, HttpMethod method, string path, Dictionary<string, string> jar, object? body, string? csrf, string? site = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null && method != HttpMethod.Get)
        {
            request.Content = JsonContent.Create(body);
        }

        if (jar.Count > 0)
        {
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", jar.Select(c => $"{c.Key}={c.Value}")));
        }

        if (csrf is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Watchpoint-Csrf", csrf);
        }

        if (site is not null)
        {
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site);
        }

        return await host.Client.SendAsync(request, Ct);
    }

    private static Dictionary<string, string> Cookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var all) ? all.ToDictionary(c => c[..c.IndexOf('=', StringComparison.Ordinal)], StringComparer.Ordinal) : [];

    private static string Value(string cookie) => cookie.Split(';')[0].Split('=', 2)[1];

    private static string[] Attributes(string cookie) => [.. cookie.Split(';').Skip(1).Select(a => a.Trim().ToLowerInvariant()).Order(StringComparer.Ordinal)];

    private static void ShouldBeTaken(HttpResponseMessage response)
    {
        var cookies = Cookies(response);
        cookies.Keys.Order().ShouldBe([Csrf, Token]);
        cookies.Values.ShouldAllBe(c => Value(c).Length == 0 && c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase) && c.Contains("secure", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A service an endpoint asks for and does not use here.</summary>
    [SuppressMessage("Performance", "CA1852:Seal internal types", Justification = "DispatchProxy derives from it")]
    private class NotUsed : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
    }

    /// <summary>Signs everybody in; each token is new. In a change of password the token names the client.</summary>
    private sealed class FakeAuthentication : IAuthenticationService
    {
        public string Current { get; private set; } = string.Empty;

        public string? Presented { get; private set; }

        public Error? Refusal { get; set; }

        private TokenPair Pair(ClientKind kind)
        {
            Current = "refresh-" + Guid.NewGuid().ToString("N");
            return new TokenPair("access", DateTimeOffset.UnixEpoch, Current, DateTimeOffset.UnixEpoch, SessionId.New(), kind);
        }

        private Task<Result<SignInOutcome>> Signed(ClientKind kind) => Task.FromResult<Result<SignInOutcome>>(new SignInOutcome.Signed(Pair(kind), new User(UserId.New(), "jdoe", "John Doe", null, null,
            "en", null, UserKind.Person, true, false, AuthSource.Local, null, null, null, null, new HashSet<ClientKind>(), [], SessionPolicy.Default, MfaPolicy.Inherit, null, false, null, null, 1)));

        public Task<Result<SignInOutcome>> SignInLocalAsync(SignInRequest request, CancellationToken ct) => Signed(request.Client.Kind);

        public Task<Result<SignInOutcome>> CompletePasswordChangeAsync(string changeToken, string newPassword, CancellationToken ct) => Signed(Enum.Parse<ClientKind>(changeToken, ignoreCase: true));

        public Task<Result<TokenPair>> RefreshAsync(string refreshToken, ClientContext client, CancellationToken ct)
        {
            Presented = refreshToken;
            return Task.FromResult<Result<TokenPair>>(Refusal is { } refusal ? refusal : Pair(client.Kind));
        }

        public Task<Result> SignOutAsync(SessionId session, CancellationToken ct) => Task.FromResult(Result.Success());

        public Task<Result<TokenPair>> VerifyMfaAsync(MfaVerification verification, CancellationToken ct) => Task.FromResult<Result<TokenPair>>(Pair(verification.Client.Kind));

        public Task<Result<MfaEnrolmentCompleted>> CompleteMfaEnrolmentAsync(string enrolmentToken, string code, ClientContext client, CancellationToken ct) =>
            Task.FromResult<Result<MfaEnrolmentCompleted>>(new MfaEnrolmentCompleted(Pair(client.Kind), new RecoveryCodes([])));

        public Task<Result> CheckKioskExitAsync(string login, string password, ClientContext client, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<WebAuthnCeremony>> BeginMfaWebAuthnAsync(string mfaToken, ClientContext client, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<TotpEnrolment>> BeginMfaEnrolmentAsync(string enrolmentToken, ClientContext client, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<UnlockOutcome>> UnlockAsync(SessionId session, UnlockRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<StepUpProof>> StepUpAsync(SessionId session, StepUpRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<WebAuthnCeremony>> BeginStepUpWebAuthnAsync(SessionId session, CancellationToken ct) => throw new NotSupportedException();

        public Result ValidateStepUp(string stepUpToken, SessionId session) => throw new NotSupportedException();
    }
}
