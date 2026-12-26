using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Oidc;
using Watchpoint.Identity.Internal.Providers;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using static Watchpoint.Identity.Contracts.ProviderTestOutcome;

namespace Watchpoint.Identity.Tests;

/// <summary>The test of a provider and where its stored secret goes (spec IDN §8.1).</summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed class ProviderTesterTests : IDisposable
{
    private const string ServiceDn = "cn=svc,dc=corp,dc=local";
    private const string Password = "svc-Bind-Password-1";
    private const string Server1 = "ldaps://dc1.corp.local:636";
    private const string Server2 = "ldaps://dc2.corp.local:636";
    private const string Issuer = "https://idp.example.com/realms/corp";
    private static readonly ChangeContext _system = new(null, "test");

    private readonly TestIdentityHarness _h = new();
    private readonly FakeDirectory _dir = new();
    private readonly FakeIdentityProvider _idp;
    private readonly OidcHttp _http;
    private readonly ProviderTester _tester;

    public ProviderTesterTests()
    {
        _dir.AddEntry(ServiceDn, Password, ("objectClass", "person"));
        _h.Ldap.Servers[Server1] = _dir;
        _idp = new FakeIdentityProvider(Issuer, "watchpoint", () => _h.Clock.GetUtcNow());
        _http = new OidcHttp(_idp);
        _tester = new ProviderTester(_h.Providers, _h.Ldap, _http, _h.Auditor, _h.Clock);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _http.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task IDN_U_185_The_test_of_a_directory_tries_every_server_and_shows_what_a_sign_in_would_read()
    {
        _dir.AddUser("jdoe", "never-asked", "Jane Doe", "jane@corp.local");
        _dir.AddGroup("Guards", "uid=jdoe,ou=people,dc=corp,dc=local");
        var group = UserGroupId.New();
        var draft = Draft(Ldap() with { Servers = [Server1, Server2] },
            new DirectoryGroupMapping("cn=Others,ou=groups,dc=corp,dc=local", null, [group]), new DirectoryGroupMapping("CN=guards, OU=groups,DC=corp,DC=local", null, [group]));

        var result = (await _tester.TestAsync(null, draft, Password, " jdoe ", _system, Ct)).Value;

        result.Passed.ShouldBeFalse("the second server does not answer");
        Steps(result, 0).ShouldBe([("connect", Passed, null), ("account", Passed, null), ("users", Passed, null), ("person", Passed, null)]);
        Steps(result, 1).ShouldBe([("connect", Failed, "refused"), ("account", NotChecked, null), ("users", NotChecked, null), ("person", NotChecked, null)]);
        var person = result.Person.ShouldNotBeNull();
        (person.DisplayName, person.Email, person.GroupCount).ShouldBe(("Jane Doe", "jane@corp.local", 1));
        person.Groups.ShouldBe(["cn=Guards,ou=groups,dc=corp,dc=local"]);
        person.Mappings.ShouldBe([1]);

        // Nothing is created, nobody signs in, and the record has no login and no secret.
        _h.UserDirectory.FindByLogin("jdoe").IsSuccess.ShouldBeFalse();
        _dir.Operations.Where(o => o.StartsWith("bind:", StringComparison.Ordinal)).ShouldBe(["bind:" + ServiceDn]);
        var record = _h.Audit.Of("identity.providerTested").ShouldHaveSingleItem();
        record.Outcome.ShouldBe(IdentityAuditOutcome.Failure);
        record.Details["servers"].ShouldBe($"{Server1}, {Server2}");
        record.Details.Values.ShouldNotContain(v => v != null && (v.Contains("jdoe", StringComparison.Ordinal) || v.Contains(Password, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task IDN_U_186_The_step_that_fails_says_why_and_the_next_ones_are_not_checked()
    {
        _dir.AddUser("jdoe", "x", "Jane Doe");
        async Task<(string, ProviderTestOutcome, string?)[]> Run(string secret, string? login) =>
            Steps((await _tester.TestAsync(null, Draft(Ldap()), secret, login, _system, Ct)).Value, 0);

        (await Run("wrong", "jdoe")).ShouldBe([("connect", Passed, null), ("account", Failed, "credentials"), ("users", NotChecked, null), ("person", NotChecked, null)]);
        (await Run(Password, "nobody")).ShouldBe([("connect", Passed, null), ("account", Passed, null), ("users", Passed, null), ("person", Failed, "notFound")]);
        (await Run(Password, null)).ShouldBe([("connect", Passed, null), ("account", Passed, null), ("users", Passed, null)]);

        // Settings that cannot be saved are not tried.
        _h.Ldap.Connections.Clear();
        var refused = await _tester.TestAsync(null, Draft(Ldap() with { Tls = LdapTlsMode.None, Servers = ["ldap://dc1.corp.local"] }), Password, null, _system, Ct);
        refused.Error.FieldErrors.Select(f => f.Code.Value).ShouldContain("identity.provider.insecure_transport");
        _h.Ldap.Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task IDN_U_187_The_test_of_an_OpenID_provider_reads_its_description_and_its_keys()
    {
        var draft = new IdentityProviderDraft("Corp SSO", IdentityProviderKind.Oidc, Oidc: new OidcProviderSettings(Issuer, "watchpoint"));
        async Task<(string, ProviderTestOutcome, string?)[]> Run(IdentityProviderDraft d) => Steps((await _tester.TestAsync(null, d, null, null, _system, Ct)).Value, 0);

        (await Run(draft)).ShouldBe([("discovery", Passed, null), ("keys", Passed, null), ("client", NotChecked, null)]);

        _idp.DeclaredIssuer = "https://idp.example.com/realms/other";
        (await Run(draft)).ShouldBe([("discovery", Failed, "invalidAnswer"), ("keys", NotChecked, null), ("client", NotChecked, null)]);
        (await Run(draft with { Oidc = draft.Oidc! with { Issuer = Issuer + "/nothing" } }))[0].ShouldBe(("discovery", Failed, "refused"));
    }

    [Fact]
    public async Task IDN_U_188_A_stored_secret_goes_only_where_it_was_stored_for()
    {
        _h.Ldap.Servers[Server2] = _dir;
        var saved = (await _h.Providers.CreateAsync(Draft(Ldap()), Password, _system, Ct)).Value;
        var other = new[]
        {
            Ldap() with { Servers = [Server2] },
            Ldap() with { Servers = [Server1, Server2] },
            Ldap() with { BindDn = "cn=other,dc=corp,dc=local" },
            Ldap() with { CertificatePin = Convert.ToBase64String(new byte[32]) },
            Ldap() with { Servers = ["ldap://dc1.corp.local:389"], Tls = LdapTlsMode.StartTls },
        };

        // The same target: other settings may change.
        var same = Draft(Ldap() with { UserSearchBase = "dc=corp,dc=local" });
        (await _tester.TestAsync(saved.Id, same, null, null, _system, Ct)).Value.Passed.ShouldBeTrue();
        foreach (var settings in other)
        {
            var tested = await _tester.TestAsync(saved.Id, Draft(settings), null, null, _system, Ct);
            tested.Error.FieldErrors.ShouldHaveSingleItem().Path.ShouldBe("/secret");
            var kept = await _h.Providers.UpdateAsync(saved.Id, Draft(settings), null, saved.Version, _system, Ct);
            kept.Error.FieldErrors.ShouldHaveSingleItem().Path.ShouldBe("/secret");
        }

        var updated = (await _h.Providers.UpdateAsync(saved.Id, same, null, saved.Version, _system, Ct)).Value;
        updated.HasSecret.ShouldBeTrue();
        (await _h.Providers.UpdateAsync(saved.Id, Draft(other[0]), Password, updated.Version, _system, Ct)).IsSuccess.ShouldBeTrue("the secret is given again");
    }

    [Fact]
    public async Task IDN_U_189_Administrators_test_ten_times_a_minute()
    {
        var admin = (await _h.UserDirectory.CreateAsync(new NewUser("root", "Root", null, null, "en", null, UserKind.Person, true, true), "Str0ng-Passw0rd-123", _system, Ct)).Value;
        var other = (await _h.UserDirectory.CreateAsync(new NewUser("clerk", "Clerk", null, null, "en", null, UserKind.Person, true, false), "Str0ng-Passw0rd-123", _system, Ct)).Value;
        Task<Result<ProviderTestResult>> Test(UserId who) => _tester.TestAsync(null, Draft(Ldap()), Password, null, new ChangeContext(who, "api"), Ct);

        (await Test(other)).Error.Code.Value.ShouldBe("identity.user.admin_required");
        for (var i = 0; i < ProviderTester.PerMinute; i++)
        {
            (await Test(admin)).IsSuccess.ShouldBeTrue();
        }

        var refused = (await Test(admin)).Error;
        refused.Kind.ShouldBe(ErrorKind.TooManyRequests);
        refused.Args["retryAfterSeconds"].ShouldBe(60);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Test(admin)).IsSuccess.ShouldBeTrue();
    }

    private static LdapProviderSettings Ldap() => new([Server1], LdapTlsMode.Ldaps, ServiceDn, "ou=people,dc=corp,dc=local", "(&(objectClass=person)(uid={login}))");

    private static IdentityProviderDraft Draft(LdapProviderSettings settings, params DirectoryGroupMapping[] mappings) =>
        new("Corp directory", IdentityProviderKind.Ldap, Mappings: mappings, Ldap: settings);

    private static (string Step, ProviderTestOutcome Outcome, string? Reason)[] Steps(ProviderTestResult result, int server) =>
        [.. result.Servers[server].Steps.Select(s => (s.Step, s.Outcome, s.Reason))];
}
