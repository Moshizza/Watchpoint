using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;
using static Watchpoint.IntegrationTests.Identity.IdentityIntegrationTests;

namespace Watchpoint.IntegrationTests.Identity;

/// <summary>T3.07: directory (OpenLDAP) and OIDC (Keycloak) sign-in end to end (spec IDN §8–§9, IDN-I-007…IDN-I-012).</summary>
[Trait("layer", "I")]
[Trait("spec", "IDN")]
public sealed class IdentityExternalIntegrationTests(PostgresContainerFixture postgres, KeycloakRealmFixture keycloak)
    : IAsyncDisposable, IClassFixture<KeycloakRealmFixture>
{
    private const string Password = "Directory-Pass-1";
    private const string JohnDn = "uid=jdoe,ou=people," + OpenLdapContainer.BaseDn;
    private const string SupervisorsDn = "cn=supervisors,ou=groups," + OpenLdapContainer.BaseDn;
    private static readonly ChangeContext _system = new(null, "integration");
    private static readonly ClientContext _desktop = new(ClientKind.Desktop, "it-desktop");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Seed = $"""
        dn: ou=people,{OpenLdapContainer.BaseDn}
        objectClass: organizationalUnit
        ou: people

        dn: ou=groups,{OpenLdapContainer.BaseDn}
        objectClass: organizationalUnit
        ou: groups

        dn: {JohnDn}
        objectClass: inetOrgPerson
        uid: jdoe
        cn: John Doe
        sn: Doe
        displayName: John Doe
        mail: john.doe@corp.example
        telephoneNumber: +33 1 23 45 67 89
        preferredLanguage: fr
        userPassword: {Password}

        dn: uid=asmith,ou=people,{OpenLdapContainer.BaseDn}
        objectClass: inetOrgPerson
        uid: asmith
        cn: Alice Smith
        sn: Smith
        displayName: Alice Smith
        userPassword: {Password}

        dn: {SupervisorsDn}
        objectClass: groupOfNames
        cn: supervisors
        member: {JohnDn}

        """;

    private readonly List<IAsyncDisposable> _owned = [];
    private readonly RecordingMappingTarget _mappings = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }

    [Fact]
    public async Task IDN_I_007_LDAP_end_to_end_with_OpenLDAP_bind_groups_JIT()
    {
        var ldap = await LdapAsync();
        var (node, auth) = await NodeAsync(nameof(IDN_I_007_LDAP_end_to_end_with_OpenLDAP_bind_groups_JIT));
        var users = node.Services.GetRequiredService<IUserDirectory>();
        var template = (await users.CreateAsync(new NewUser("tpl-supervisors", "Supervisors", Kind: UserKind.Template), null, _system, Ct)).Value;
        var group = UserGroupId.New();
        var provider = await ProviderAsync(node, Settings(ldap, LdapTlsMode.StartTls, $"ldap://{ldap.Host}:{ldap.LdapPort}") with { CaCertificatePem = ldap.CaCertificatePem },
            [new DirectoryGroupMapping(SupervisorsDn.ToUpperInvariant(), template, [group])]);

        var signed = (await auth.SignInLocalAsync(new SignInRequest("jdoe", Password, _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
        var user = signed.User;
        (user.Login, user.DisplayName, user.Email, user.Phone, user.Language).ShouldBe(("jdoe", "John Doe", "john.doe@corp.example", "+33 1 23 45 67 89", "fr"));
        (user.AuthSource, user.ExternalProvider, user.Kind).ShouldBe((AuthSource.Directory, provider.Id.ToString(), UserKind.Person));
        Guid.TryParse(user.ExternalId, out _).ShouldBeTrue();    // entryUUID
        var mapping = _mappings.Requests.ShouldHaveSingleItem();
        (mapping.User, mapping.TemplateUser, mapping.AddToGroups.Single()).ShouldBe((user.Id, (UserId?)template, group));

        // The same account at the next sign-in; a user outside the mapped groups gets no mapping.
        (await auth.SignInLocalAsync(new SignInRequest("JDOE", Password, _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>().User.Id.ShouldBe(user.Id);
        var alice = (await auth.SignInLocalAsync(new SignInRequest("asmith", Password, _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>().User;
        _mappings.Requests.ShouldAllBe(r => r.User != alice.Id || r.TemplateUser == null);

        // Wrong password, unknown login, filter injection: the generic error.
        foreach (var (login, password) in new[] { ("jdoe", "wrong-Password-1"), ("nobody", Password), ("*", Password), ("jdoe)(uid=*", Password) })
        {
            (await auth.SignInLocalAsync(new SignInRequest(login, password, _desktop), Ct)).Error.Code.Value.ShouldBe("identity.signin.invalid_credentials", login);
        }
    }

    [Fact]
    public async Task IDN_I_008_LDAPS_with_custom_CA_and_pin()
    {
        var ldap = await LdapAsync();
        var (node, auth) = await NodeAsync(nameof(IDN_I_008_LDAPS_with_custom_CA_and_pin));
        var store = node.Services.GetRequiredService<IIdentityProviderStore>();
        var ldaps = Settings(ldap, LdapTlsMode.Ldaps, $"ldaps://{ldap.Host}:{ldap.LdapsPort}") with { CaCertificatePem = ldap.CaCertificatePem, CertificatePin = ldap.ServerPin };
        var provider = await ProviderAsync(node, ldaps, []);

        (await auth.SignInLocalAsync(new SignInRequest("jdoe", Password, _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();

        // Another pin, or the system trust store (the test CA is not in it): the server is not trusted → unavailable.
        foreach (var settings in new[] { ldaps with { CertificatePin = Convert.ToBase64String(new byte[32]) }, ldaps with { CaCertificatePem = null, CertificatePin = null } })
        {
            var current = (await store.GetAsync(provider.Id, Ct)).Value;
            (await store.UpdateAsync(provider.Id, Draft(settings, []), OpenLdapContainer.AdminPassword, current.Version, _system, Ct)).IsSuccess.ShouldBeTrue();
            (await auth.SignInLocalAsync(new SignInRequest("jdoe", Password, _desktop), Ct)).Error.Code.Value.ShouldBe("identity.directory.unavailable");
        }
    }

    [Fact]
    public async Task IDN_I_016_The_test_of_a_directory_passes_and_fails_where_a_sign_in_does()
    {
        var ldap = await LdapAsync();
        var (node, _) = await NodeAsync("idn-i-016");
        var tester = node.Services.GetRequiredService<IIdentityProviderTester>();
        var settings = Settings(ldap, LdapTlsMode.Ldaps, $"ldaps://{ldap.Host}:{ldap.LdapsPort}") with { CaCertificatePem = ldap.CaCertificatePem };
        async Task<ProviderTestResult> Test(LdapProviderSettings s, string secret, string? login) =>
            (await tester.TestAsync(null, Draft(s, [new DirectoryGroupMapping(SupervisorsDn, null, [UserGroupId.New()])]), secret, login, _system, Ct)).Value;
        static string Failure(ProviderTestResult result) => result.Servers.Single().Steps.Where(s => s.Outcome == ProviderTestOutcome.Failed).Select(s => s.Step + ":" + s.Reason).Single();

        var found = await Test(settings, OpenLdapContainer.AdminPassword, "jdoe");
        found.Passed.ShouldBeTrue();
        var person = found.Person.ShouldNotBeNull();
        (person.DisplayName, person.Email, person.GroupCount).ShouldBe(("John Doe", "john.doe@corp.example", 1));
        person.Mappings.ShouldBe([0]);
        (await Test(settings, OpenLdapContainer.AdminPassword, null)).Passed.ShouldBeTrue();

        Failure(await Test(settings, "wrong", null)).ShouldBe("account:credentials");
        Failure(await Test(settings with { CaCertificatePem = null }, OpenLdapContainer.AdminPassword, null)).ShouldBe("connect:certificate");
        Failure(await Test(settings with { UserSearchBase = "ou=nothing," + OpenLdapContainer.BaseDn }, OpenLdapContainer.AdminPassword, null)).ShouldBe("users:baseUnknown");
        Failure(await Test(settings with { Servers = [$"ldaps://{ldap.Host}:1"] }, OpenLdapContainer.AdminPassword, null)).ShouldBe("connect:unreachable");
        node.Services.GetRequiredService<IUserDirectory>().FindByLogin("jdoe").IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task IDN_I_009_OIDC_end_to_end_with_Keycloak_code_and_PKCE()
    {
        var kc = await keycloak.GetAsync(Ct);
        var (node, _) = await NodeAsync(nameof(IDN_I_009_OIDC_end_to_end_with_Keycloak_code_and_PKCE));
        var provider = await ProviderAsync(node, OidcSettings(kc), []);
        var oidc = node.Services.GetRequiredService<IOidcSignIn>();

        var signed = await OidcSignInAsync(oidc, provider, "kc.user", KeycloakRealmFixture.UserPassword);
        var user = signed.User;
        (user.Login, user.DisplayName, user.Email).ShouldBe(("kc.user", "Kim Chen", "kc.user@corp.example"));
        (user.AuthSource, user.ExternalProvider).ShouldBe((AuthSource.Oidc, provider.Id.ToString()));
        user.ExternalId.ShouldNotBeNullOrEmpty();

        // Second sign-in: same account; a wrong password never reaches the node.
        (await OidcSignInAsync(oidc, provider, "kc.user", KeycloakRealmFixture.UserPassword)).User.Id.ShouldBe(user.Id);
        var start = (await oidc.StartAsync(new OidcStartRequest(provider.Id, _desktop, KeycloakRealmFixture.DesktopRedirect, KeycloakRealmFixture.Callback), Ct)).Value;
        await Should.ThrowAsync<InvalidOperationException>(() => KeycloakContainer.SignInAsync(start, "kc.user", "wrong-Password-1", Ct));
    }

    [Fact]
    public async Task IDN_I_010_OIDC_with_groups_claim_and_mapping()
    {
        var kc = await keycloak.GetAsync(Ct);
        var (node, _) = await NodeAsync(nameof(IDN_I_010_OIDC_with_groups_claim_and_mapping));
        var users = node.Services.GetRequiredService<IUserDirectory>();
        var template = (await users.CreateAsync(new NewUser("tpl-supervisors", "Supervisors", Kind: UserKind.Template), null, _system, Ct)).Value;
        var group = UserGroupId.New();
        var provider = await ProviderAsync(node, OidcSettings(kc) with { Claims = OidcClaimMap.Default with { Groups = "groups" } },
            [new DirectoryGroupMapping("/other", null, [UserGroupId.New()]), new DirectoryGroupMapping("/watchpoint-supervisors", template, [group])]);

        var signed = await OidcSignInAsync(node.Services.GetRequiredService<IOidcSignIn>(), provider, "kc.user", KeycloakRealmFixture.UserPassword);

        var mapping = _mappings.Requests.ShouldHaveSingleItem();
        (mapping.User, mapping.TemplateUser, mapping.TemplateGroup).ShouldBe((signed.User.Id, (UserId?)template, "/watchpoint-supervisors"));
        mapping.AddToGroups.ShouldBe([group]);
    }

    [Fact]
    public async Task IDN_I_011_Directory_change_of_display_name_synced_at_next_sign_in()
    {
        var ldap = await LdapAsync();
        var (node, auth) = await NodeAsync(nameof(IDN_I_011_Directory_change_of_display_name_synced_at_next_sign_in));
        await ProviderAsync(node, Settings(ldap, LdapTlsMode.StartTls, $"ldap://{ldap.Host}:{ldap.LdapPort}") with { CaCertificatePem = ldap.CaCertificatePem }, []);
        var first = (await auth.SignInLocalAsync(new SignInRequest("jdoe", Password, _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>().User;

        await ldap.ModifyAsync($"""
            dn: {JohnDn}
            changetype: modify
            replace: displayName
            displayName: John A. Doe
            -
            replace: mail
            mail: jdoe@corp.example

            """, Ct);

        var second = (await auth.SignInLocalAsync(new SignInRequest("jdoe", Password, _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>().User;
        second.Id.ShouldBe(first.Id);
        (second.DisplayName, second.Email).ShouldBe(("John A. Doe", "jdoe@corp.example"));
        var stored = node.Services.GetRequiredService<IUserDirectory>().Get(first.Id).Value;
        (stored.DisplayName, stored.Email).ShouldBe(("John A. Doe", "jdoe@corp.example"));
    }

    [Fact]
    public async Task IDN_I_012_Directory_down_while_break_glass_works()
    {
        var ldap = await LdapAsync();
        var (node, auth) = await NodeAsync(nameof(IDN_I_012_Directory_down_while_break_glass_works));
        var users = node.Services.GetRequiredService<IUserDirectory>();
        (await users.CreateAsync(new NewUser("breakglass", "Break Glass", Kind: UserKind.BreakGlass), "Kestrel-Harbor-42!", _system, Ct)).IsSuccess.ShouldBeTrue();
        await ProviderAsync(node, Settings(ldap, LdapTlsMode.StartTls, $"ldap://{ldap.Host}:{ldap.LdapPort}") with { CaCertificatePem = ldap.CaCertificatePem }, []);
        (await auth.SignInLocalAsync(new SignInRequest("jdoe", Password, _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();

        await ldap.StopAsync(Ct);

        (await auth.SignInLocalAsync(new SignInRequest("jdoe", Password, _desktop), Ct)).Error.Code.Value.ShouldBe("identity.directory.unavailable");
        (await auth.SignInLocalAsync(new SignInRequest("breakglass", "Kestrel-Harbor-42!", _desktop, Reason: "directory down"), Ct))
            .Value.ShouldBeOfType<SignInOutcome.Signed>().User.Kind.ShouldBe(UserKind.BreakGlass);
    }

    private static LdapProviderSettings Settings(OpenLdapContainer ldap, LdapTlsMode tls, string server) =>
        new([server], tls, OpenLdapContainer.AdminDn, "ou=people," + OpenLdapContainer.BaseDn, "(&(objectClass=inetOrgPerson)(uid={login}))",
            LdapGroupMembership.GroupSearch, new LdapAttributeMap(UniqueId: "entryUUID"),
            GroupSearchBase: "ou=groups," + OpenLdapContainer.BaseDn, GroupFilter: "(&(objectClass=groupOfNames)(member={dn}))");

    private static OidcProviderSettings OidcSettings(KeycloakContainer kc) => new(kc.Issuer, KeycloakRealmFixture.ClientId, AllowInsecureHttp: true);

    private static IdentityProviderDraft Draft(LdapProviderSettings settings, IReadOnlyList<DirectoryGroupMapping> mappings) =>
        new("Corp directory", IdentityProviderKind.Ldap, Mappings: mappings, Ldap: settings);

    private static async Task<IdentityProvider> ProviderAsync(IdentityNode node, LdapProviderSettings settings, IReadOnlyList<DirectoryGroupMapping> mappings)
    {
        var created = await node.Services.GetRequiredService<IIdentityProviderStore>().CreateAsync(Draft(settings, mappings), OpenLdapContainer.AdminPassword, _system, Ct);
        return Created(created);
    }

    private static async Task<IdentityProvider> ProviderAsync(IdentityNode node, OidcProviderSettings settings, IReadOnlyList<DirectoryGroupMapping> mappings)
    {
        var created = await node.Services.GetRequiredService<IIdentityProviderStore>()
            .CreateAsync(new IdentityProviderDraft("Keycloak", IdentityProviderKind.Oidc, Mappings: mappings, Oidc: settings), null, _system, Ct);
        return Created(created);
    }

    private static IdentityProvider Created(Result<IdentityProvider> created)
    {
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? "" : created.Error.Code.Value + " " + string.Join(", ", created.Error.FieldErrors.Select(f => f.Path + " " + f.Code.Value)));
        return created.Value;
    }

    private static async Task<SignInOutcome.Signed> OidcSignInAsync(IOidcSignIn oidc, IdentityProvider provider, string username, string password)
    {
        var start = (await oidc.StartAsync(new OidcStartRequest(provider.Id, _desktop, KeycloakRealmFixture.DesktopRedirect, KeycloakRealmFixture.Callback), Ct)).Value;
        var back = await KeycloakContainer.SignInAsync(start, username, password, Ct);
        back.GetLeftPart(UriPartial.Path).ShouldBe(KeycloakRealmFixture.Callback);
        var query = System.Web.HttpUtility.ParseQueryString(back.Query);
        var redirect = (await oidc.CallbackAsync(query["code"], query["state"], query["error"], Ct)).Value;
        redirect.ShouldStartWith(KeycloakRealmFixture.DesktopRedirect + "?exchangeCode=", Case.Sensitive, redirect);
        var exchange = System.Web.HttpUtility.ParseQueryString(new Uri(redirect).Query)["exchangeCode"]!;
        return (await oidc.ExchangeAsync(exchange, _desktop, Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
    }

    private async Task<OpenLdapContainer> LdapAsync()
    {
        var ldap = await OpenLdapContainer.StartAsync(Seed, null, Ct);
        _owned.Add(ldap);
        return ldap;
    }

    private async Task<(IdentityNode Node, IAuthenticationService Auth)> NodeAsync(string name)
    {
        var db = await postgres.CreateDatabaseAsync(nameof(IdentityExternalIntegrationTests) + "." + name, Ct);
        _owned.Add(db);
        var data = Path.Combine(Path.GetTempPath(), "wp-idn-i-" + Guid.NewGuid().ToString("N")[..12]);
        _owned.Add(new DeleteDirectory(data));
        var secrets = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Secrets:MasterKeyProvider"] = "file" }).Build();
        var node = await IdentityIntegrationTests.NodeAsync(db, configure: s =>
        {
            s.AddWatchpointSecrets(secrets, o => (o.DataDirectory, o.NodeId) = (data, "node-1"));
            s.AddSingleton<IDirectoryMappingTarget>(_mappings);
        });
        _owned.Add(node);
        return (node, node.Services.GetRequiredService<IAuthenticationService>());
    }

    private sealed class DeleteDirectory(string path) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingMappingTarget : IDirectoryMappingTarget
    {
        private readonly ConcurrentQueue<DirectoryMappingRequest> _requests = new();

        public IReadOnlyList<DirectoryMappingRequest> Requests => [.. _requests];

        public Task<Result> ApplyAsync(DirectoryMappingRequest request, CancellationToken ct)
        {
            _requests.Enqueue(request);
            return Task.FromResult(Result.Success());
        }
    }
}

/// <summary>One Keycloak (realm <c>watchpoint</c>: public client with PKCE, a user in group <c>watchpoint-supervisors</c>) per test class.</summary>
public sealed class KeycloakRealmFixture : IAsyncDisposable
{
    public const string ClientId = "watchpoint";
    public const string UserPassword = "Keycloak-User-Pass-1";
    public const string Callback = "http://127.0.0.1:9/api/v1/auth/oidc/callback";
    public const string DesktopRedirect = "http://127.0.0.1:50123/callback";

    private const string Realm = """
        {
          "realm": "watchpoint",
          "enabled": true,
          "groups": [ { "name": "watchpoint-supervisors" } ],
          "users": [
            {
              "username": "kc.user", "enabled": true, "email": "kc.user@corp.example", "emailVerified": true,
              "firstName": "Kim", "lastName": "Chen",
              "credentials": [ { "type": "password", "value": "Keycloak-User-Pass-1", "temporary": false } ],
              "groups": [ "/watchpoint-supervisors" ]
            }
          ],
          "clients": [
            {
              "clientId": "watchpoint", "enabled": true, "publicClient": true,
              "standardFlowEnabled": true, "directAccessGrantsEnabled": false,
              "redirectUris": [ "http://127.0.0.1:9/*" ],
              "attributes": { "pkce.code.challenge.method": "S256" },
              "protocolMappers": [
                {
                  "name": "groups", "protocol": "openid-connect", "protocolMapper": "oidc-group-membership-mapper",
                  "config": { "claim.name": "groups", "full.path": "true", "id.token.claim": "true", "access.token.claim": "true", "userinfo.token.claim": "true" }
                }
              ]
            }
          ]
        }
        """;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private KeycloakContainer? _container;

    public async Task<KeycloakContainer> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return _container ??= await KeycloakContainer.StartAsync("watchpoint", Realm, null, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        _gate.Dispose();
    }
}
