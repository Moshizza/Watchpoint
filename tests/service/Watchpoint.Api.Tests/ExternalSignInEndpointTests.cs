using System.Net;
using System.Net.Http.Json;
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

/// <summary>T3.07: the OIDC sign-in and identity provider endpoints (spec IDN §7.2, §8–§9) over HTTP.</summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed class ExternalSignInEndpointTests
{
    private static readonly string[] _dc1 = ["ldaps://dc1.corp.local:636"];
    private static readonly string[] _dc2 = ["ldaps://dc2.corp.local:636"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<ApiHost> HostAsync(FakeOidc oidc, FakeProviderStore? store = null, FakeTester? tester = null) =>
        ApiHost.StartAsync(_ => { }, services: s =>
        {
            s.AddSingleton<IOidcSignIn>(oidc);
            s.AddSingleton<IIdentityProviderStore>(store ?? new FakeProviderStore());
            s.AddSingleton<IIdentityProviderTester>(tester ?? new FakeTester());
        });

    [Fact]
    public async Task IDN_U_041_Start_redirects_to_the_provider_with_the_node_callback()
    {
        var oidc = new FakeOidc();
        await using var host = await HostAsync(oidc);
        var id = Guid.NewGuid();

        using var response = await host.Client.GetAsync(
            $"/api/v1/auth/oidc/{id}/start?clientKind=desktop&clientInstanceId=inst-1&redirect={Uri.EscapeDataString("http://127.0.0.1:5000/callback")}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldBe("https://idp.example.com/auth?state=s");
        var start = oidc.Starts.ShouldHaveSingleItem();
        start.ProviderId.ShouldBe(id);
        start.Client.Kind.ShouldBe(ClientKind.Desktop);
        start.Client.ClientInstanceId.ShouldBe("inst-1");
        start.Redirect.ShouldBe("http://127.0.0.1:5000/callback");
        start.CallbackUrl.ShouldBe("http://localhost/api/v1/auth/oidc/callback");

        var problem = await ProblemOf(await host.Client.GetAsync($"/api/v1/auth/oidc/{id}/start?clientKind=robot", Ct), HttpStatusCode.BadRequest, "common.validation.failed");
        problem.GetRawText().ShouldContain("/redirect");

        var providers = JsonDocument.Parse(await host.Client.GetStringAsync("/api/v1/auth/oidc/providers", Ct)).RootElement;
        providers.EnumerateArray().Single().GetProperty("name").GetString().ShouldBe("Corp");
    }

    [Fact]
    public async Task IDN_U_042_Callback_redirects_to_the_client_or_answers_401_without_a_state()
    {
        var oidc = new FakeOidc();
        await using var host = await HostAsync(oidc);

        using var ok = await host.Client.GetAsync("/api/v1/auth/oidc/callback?code=c&state=good", Ct);
        ok.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        ok.Headers.Location!.ToString().ShouldBe("watchpoint://auth/callback?exchangeCode=x");

        using var denied = await host.Client.GetAsync("/api/v1/auth/oidc/callback?error=access_denied&state=good", Ct);
        denied.Headers.Location!.ToString().ShouldBe("watchpoint://auth/callback?error=identity.oidc.provider_error");

        await ProblemOf(await host.Client.GetAsync("/api/v1/auth/oidc/callback?code=c&state=bad", Ct), HttpStatusCode.Unauthorized, "identity.oidc.state_invalid");
    }

    [Fact]
    public async Task IDN_U_046_Exchange_returns_the_sign_in_outcome()
    {
        var oidc = new FakeOidc();
        await using var host = await HostAsync(oidc);

        using var response = await host.Client.PostAsJsonAsync("/api/v1/auth/oidc/exchange", new { exchangeCode = "x", clientKind = "mobile", clientInstanceId = "m-1" }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.GetProperty("accessToken").GetString().ShouldBe("access");
        body.GetProperty("user").GetProperty("login").GetString().ShouldBe("jdoe");
        oidc.Exchanges.ShouldHaveSingleItem().Kind.ShouldBe(ClientKind.Mobile);

        await ProblemOf(await host.Client.PostAsJsonAsync("/api/v1/auth/oidc/exchange", new { exchangeCode = "used", clientKind = "mobile", clientInstanceId = "m-1" }, Ct),
            HttpStatusCode.Unauthorized, "identity.oidc.state_invalid");
        await ProblemOf(await host.Client.PostAsJsonAsync("/api/v1/auth/oidc/exchange", new { clientKind = "mobile", clientInstanceId = "m-1" }, Ct),
            HttpStatusCode.BadRequest, "common.validation.failed");
    }

    [Fact]
    public async Task IDN_U_049_Provider_endpoints_take_a_secret_but_never_return_one()
    {
        var store = new FakeProviderStore();
        await using var host = await HostAsync(new FakeOidc(), store);
        await ProblemOf(await host.Client.GetAsync("/api/v1/identity-providers", Ct), HttpStatusCode.Unauthorized, "common.unauthenticated");
        using var admin = host.ClientFor(admin: true);

        using var created = await admin.PostAsJsonAsync("/api/v1/identity-providers", new
        {
            name = "Corp AD",
            kind = "ldap",
            provisioning = "existingOnly",
            ldap = new { servers = _dc1, tls = "ldaps", bindDn = "CN=svc,DC=corp", userSearchBase = "DC=corp", userFilter = "(sAMAccountName={login})" },
            secret = "bind-Password-1",
        }, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var text = await created.Content.ReadAsStringAsync(Ct);
        text.ShouldNotContain("bind-Password-1");
        var json = JsonDocument.Parse(text).RootElement;
        json.GetProperty("hasSecret").GetBoolean().ShouldBeTrue();
        json.GetProperty("kind").GetString().ShouldBe("ldap");
        json.GetProperty("ldap").GetProperty("tls").GetString().ShouldBe("ldaps");
        created.Headers.ETag!.Tag.ShouldBe("\"1\"");
        store.Secrets.ShouldHaveSingleItem().ShouldBe("bind-Password-1");
        store.Drafts.Last().Provisioning.ShouldBe(ProvisioningMode.ExistingOnly);

        var id = json.GetProperty("id").GetGuid();
        (await admin.GetStringAsync("/api/v1/identity-providers", Ct)).ShouldNotContain("bind-Password-1");

        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/identity-providers/{id}")
        {
            Content = JsonContent.Create(new { name = "Corp AD 2", kind = "ldap", ldap = new { servers = _dc2, tls = "ldaps", bindDn = "CN=svc,DC=corp", userSearchBase = "DC=corp", userFilter = "(uid={login})" } }),
        };
        update.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"1\""));
        (await admin.SendAsync(update, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        store.Secrets.Last().ShouldBeNull();    // omitted → kept
        store.Versions.Last().ShouldBe(1);

        (await admin.DeleteAsync($"/api/v1/identity-providers/{id}", Ct)).IsSuccessStatusCode.ShouldBeTrue();
    }

    [Fact]
    public async Task IDN_U_190_The_test_endpoint_takes_the_settings_of_a_form_and_answers_with_steps()
    {
        var tester = new FakeTester();
        await using var host = await HostAsync(new FakeOidc(), tester: tester);
        var id = Guid.NewGuid();
        object Body(string login) => new
        {
            id,
            login,
            provider = new
            {
                name = "Corp AD",
                kind = "ldap",
                ldap = new { servers = _dc1, tls = "startTls", bindDn = "CN=svc,DC=corp", userSearchBase = "DC=corp", userFilter = "(uid={login})" },
                secret = "bind-Password-1",
            },
        };
        await ProblemOf(await host.Client.PostAsJsonAsync("/api/v1/identity-providers/test", Body("jdoe"), Ct), HttpStatusCode.Unauthorized, "common.unauthenticated");
        using var admin = host.ClientFor(admin: true);

        using var response = await admin.PostAsJsonAsync("/api/v1/identity-providers/test", Body("jdoe"), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var text = await response.Content.ReadAsStringAsync(Ct);
        text.ShouldNotContain("bind-Password-1");
        var step = JsonDocument.Parse(text).RootElement.GetProperty("servers")[0].GetProperty("steps")[0];
        (step.GetProperty("step").GetString(), step.GetProperty("outcome").GetString(), step.GetProperty("reason").GetString()).ShouldBe(("connect", "failed", "unreachable"));
        tester.Asked.ShouldHaveSingleItem().ShouldBe((id, LdapTlsMode.StartTls, "bind-Password-1", "jdoe"));

        await ProblemOf(await admin.PostAsJsonAsync("/api/v1/identity-providers/test", new { id }, Ct), HttpStatusCode.BadRequest, "common.validation.failed");
    }

    internal sealed class FakeTester : IIdentityProviderTester
    {
        public List<(Guid? Id, LdapTlsMode Tls, string? Secret, string? Login)> Asked { get; } = [];

        public Task<Result<ProviderTestResult>> TestAsync(Guid? id, IdentityProviderDraft draft, string? secret, string? login, ChangeContext ctx, CancellationToken ct)
        {
            ctx.Actor.ShouldNotBeNull();
            Asked.Add((id, draft.Ldap!.Tls, secret, login));
            return Task.FromResult<Result<ProviderTestResult>>(new ProviderTestResult(false,
                [new ProviderTestServer(draft.Ldap.Servers[0], [new ProviderTestStep("connect", ProviderTestOutcome.Failed, "unreachable")])], null));
        }
    }

    internal sealed class FakeOidc : IOidcSignIn
    {
        public List<OidcStartRequest> Starts { get; } = [];

        public List<ClientContext> Exchanges { get; } = [];

        public Task<IReadOnlyList<OidcProviderInfo>> ListProvidersAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OidcProviderInfo>>([new OidcProviderInfo(Guid.NewGuid(), "Corp")]);

        public Task<Result<Uri>> StartAsync(OidcStartRequest request, CancellationToken ct)
        {
            Starts.Add(request);
            return Task.FromResult<Result<Uri>>(new Uri("https://idp.example.com/auth?state=s"));
        }

        public Task<Result<string>> CallbackAsync(string? code, string? state, string? idpError, CancellationToken ct) =>
            Task.FromResult(state != "good" ? (Result<string>)IdentityErrors.OidcStateInvalid()
                : idpError is not null ? "watchpoint://auth/callback?error=identity.oidc.provider_error"
                : "watchpoint://auth/callback?exchangeCode=x");

        public Task<Result<SignInOutcome>> ExchangeAsync(string exchangeCode, ClientContext client, CancellationToken ct)
        {
            Exchanges.Add(client);
            if (exchangeCode != "x")
            {
                return Task.FromResult<Result<SignInOutcome>>(IdentityErrors.OidcStateInvalid());
            }

            var user = new User(UserId.New(), "jdoe", "John Doe", null, null, "en", null, UserKind.Person, true, false, AuthSource.Oidc, "sub", null, null, null,
                new HashSet<ClientKind>(), [], SessionPolicy.Default, MfaPolicy.Inherit, null, false, null, null, 1);
            var now = DateTimeOffset.UnixEpoch;
            return Task.FromResult<Result<SignInOutcome>>(new SignInOutcome.Signed(new TokenPair("access", now, "refresh", now, SessionId.New(), client.Kind), user));
        }
    }

    internal sealed class FakeProviderStore : IIdentityProviderStore
    {
        private readonly Dictionary<Guid, IdentityProvider> _providers = [];

        public List<IdentityProviderDraft> Drafts { get; } = [];

        public List<string?> Secrets { get; } = [];

        public List<long> Versions { get; } = [];

        public Task<IReadOnlyList<IdentityProvider>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<IdentityProvider>>([.. _providers.Values]);

        public Task<Result<IdentityProvider>> GetAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<Result<IdentityProvider>>(_providers.TryGetValue(id, out var p) ? p : IdentityErrors.ProviderNotFound(id));

        public Task<Result> ValidateAsync(IdentityProviderDraft draft, bool hasSecret, CancellationToken ct) => Task.FromResult(Result.Success());

        public Task<Result<IdentityProvider>> CreateAsync(IdentityProviderDraft draft, string? secret, ChangeContext ctx, CancellationToken ct)
        {
            ctx.Actor.ShouldNotBeNull();
            Drafts.Add(draft);
            Secrets.Add(secret);
            var p = Of(Guid.NewGuid(), draft, secret is not null, 1);
            _providers[p.Id] = p;
            return Task.FromResult<Result<IdentityProvider>>(p);
        }

        public Task<Result<IdentityProvider>> UpdateAsync(Guid id, IdentityProviderDraft draft, string? secret, long expectedVersion, ChangeContext ctx, CancellationToken ct)
        {
            Drafts.Add(draft);
            Secrets.Add(secret);
            Versions.Add(expectedVersion);
            var p = Of(id, draft, true, expectedVersion + 1);
            _providers[id] = p;
            return Task.FromResult<Result<IdentityProvider>>(p);
        }

        public Task<Result> DeleteAsync(Guid id, ChangeContext ctx, CancellationToken ct) =>
            Task.FromResult(_providers.Remove(id) ? Result.Success() : Result.Failure(IdentityErrors.ProviderNotFound(id)));

        private static IdentityProvider Of(Guid id, IdentityProviderDraft d, bool hasSecret, long version) =>
            new(id, d.Name, d.Kind, d.Enabled, d.Order, d.Provisioning, d.Mappings ?? [], d.Ldap, d.Oidc, hasSecret, version);
    }
}
