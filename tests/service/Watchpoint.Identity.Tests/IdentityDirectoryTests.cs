using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Directory;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Logging;

namespace Watchpoint.Identity.Tests;

/// <summary>T3.07: directory sign-in — LDAP / Active Directory (spec IDN §8), IDN-U-031…IDN-U-040, IDN-U-049, IDN-U-050.</summary>
[Trait("layer", "U")]
[Trait("spec", "IDN")]
public sealed class IdentityDirectoryTests : IDisposable
{
    private const string ServiceDn = "cn=svc,dc=corp,dc=local";
    private const string ServicePassword = "svc-Bind-Password-1";
    private const string Server1 = "ldaps://dc1.corp.local:636";
    private const string Server2 = "ldaps://dc2.corp.local:636";
    private static readonly ChangeContext _system = new(null, "test");
    private static readonly ClientContext _desktop = new(ClientKind.Desktop, "inst-1", RemoteIp: IPAddress.Parse("10.1.2.3"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestIdentityHarness _h = new();
    private readonly FakeDirectory _dir = new();

    public IdentityDirectoryTests()
    {
        _dir.AddEntry(ServiceDn, ServicePassword, ("objectClass", "person"));
        _h.Ldap.Servers["ldaps://dc1.corp.local:636"] = _dir;
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public void IDN_U_031_Filter_and_DN_escaping_defeat_injection()
    {
        // RFC 4515: the five specials and controls become \XX; non-ASCII too (the result is plain ASCII).
        LdapEscaping.EscapeFilterValue("a*b(c)d\\e\0f").ShouldBe("a\\2ab\\28c\\29d\\5ce\\00f");
        LdapEscaping.EscapeFilterValue("é").ShouldBe("\\c3\\a9");
        LdapEscaping.EscapeFilterValue("jdoe").ShouldBe("jdoe");

        // RFC 4514: specials escaped, leading '#'/space and trailing space escaped.
        LdapEscaping.EscapeDnValue("Doe, John+x\"<y>;=").ShouldBe("Doe\\, John\\+x\\\"\\<y\\>\\;\\=");
        LdapEscaping.EscapeDnValue("#admin ").ShouldBe("\\#admin\\ ");
        LdapEscaping.EscapeDnValue(" lead").ShouldBe("\\ lead");
        LdapEscaping.EscapeDnValue("a\0b").ShouldBe("a\\00b");

        // Injection attempts: whatever the login, the user filter stays one equality on that exact value.
        var settings = Settings();
        foreach (var attack in new[] { "*", "*)(uid=*", "admin)(|(objectClass=*", "x)(!(uid=y", "\\2a", "a\0b", "))))))" })
        {
            var filter = LdapAuthenticator.UserFilter(settings, attack);
            LdapFilter.TryParse(filter, out var parsed).ShouldBeTrue(filter);
            var and = parsed.ShouldBeOfType<LdapFilter.And>();
            and.Filters.Count.ShouldBe(2);
            var equality = and.Filters[1].ShouldBeOfType<LdapFilter.Compare>();
            equality.Tag.ShouldBe(3);
            equality.Attribute.ShouldBe("uid");
            Encoding.UTF8.GetString(equality.Value).ShouldBe(attack);
        }

        // The group filter carries the user DN escaped the same way.
        var groupFilter = LdapAuthenticator.GroupFilter(settings with { GroupMembership = LdapGroupMembership.NestedMemberOf }, "cn=a*)(b,dc=x")!;
        groupFilter.ShouldBe("(member:1.2.840.113556.1.4.1941:=cn=a\\2a\\29\\28b,dc=x)");

        // Malformed filters are refused by the parser.
        foreach (var bad in new[] { "", "uid=x", "(uid=x", "(uid=x))", "(&)", "(uid=a(b)", "(uid=\\zz)", "(=x)", "(" + new string('(', 40) })
        {
            LdapFilter.TryParse(bad, out _).ShouldBeFalse(bad);
        }
    }

    [Fact]
    public async Task IDN_U_202_A_person_of_a_directory_unlocks_and_steps_up_with_the_password_of_the_directory()
    {
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe");
        await ProviderAsync();
        var auth = _h.CreateAuthService();
        var session = (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>().Tokens.Session;

        (await auth.UnlockAsync(session, new UnlockRequest("Directory-Pass-1"), Ct)).Value.ShouldBe(UnlockOutcome.Unlocked);
        (await auth.StepUpAsync(session, new StepUpRequest("Directory-Pass-1"), Ct)).IsSuccess.ShouldBeTrue();
        (await auth.UnlockAsync(session, new UnlockRequest("Directory-Pass-2"), Ct)).Error.Code.Value.ShouldBe("identity.stepup.invalid");
        (await auth.StepUpAsync(session, new StepUpRequest("Directory-Pass-2"), Ct)).Error.Code.Value.ShouldBe("identity.stepup.invalid");

        // A directory that does not answer is said, and is no wrong password.
        _h.Ldap.Servers.Clear();
        var before = _h.Audit.Of("identity.unlock").Count();
        (await auth.UnlockAsync(session, new UnlockRequest("Directory-Pass-1"), Ct)).Error.Code.Value.ShouldBe("identity.directory.unavailable");
        _h.Audit.Of("identity.unlock").Count().ShouldBe(before);
    }

    [Fact]
    public async Task IDN_U_031_Injected_login_matches_nobody_at_sign_in()
    {
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe");
        _dir.AddUser("asmith", "Directory-Pass-2", "Alice Smith");
        await ProviderAsync();
        var auth = _h.CreateAuthService();

        foreach (var attack in new[] { "*", "*)(uid=*", "jdoe)(|(uid=*" })
        {
            (await auth.SignInLocalAsync(new SignInRequest(attack, "Directory-Pass-1", _desktop), Ct)).Error.Code.Value.ShouldBe("identity.signin.invalid_credentials");
        }

        _dir.Operations.Where(o => o.StartsWith("search:", StringComparison.Ordinal)).ShouldAllBe(o => o.Contains("(uid=") && !o.Contains("(uid=*)"));
        _h.UserDirectory.Query(new UserQuery(AuthSource: AuthSource.Directory), new Watchpoint.Kernel.Paging.PageRequest()).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task IDN_U_032_Search_with_the_service_account_then_bind_as_the_user()
    {
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe");
        _dir.AddUser("asmith", "Directory-Pass-2", "Alice Smith");
        await ProviderAsync();
        var auth = _h.CreateAuthService();

        var signed = (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
        signed.User.AuthSource.ShouldBe(AuthSource.Directory);
        _dir.Operations.ToList().ShouldBe([
            "bind:" + ServiceDn,
            "search:(&(objectClass=person)(uid=jdoe))",
            "bind:uid=jdoe,ou=people,dc=corp,dc=local",
        ]);
        _h.Vault.Reads.ShouldContain(r => r.Purpose == "ldap-bind");
        _h.Audit.Of("identity.signedIn").Single().Details["method"].ShouldBe("directory");

        // Wrong password → invalid_credentials, counted for the lockout of the (now known) user.
        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Wrong-Password-1", _desktop), Ct)).Error.Code.Value.ShouldBe("identity.signin.invalid_credentials");
        _h.Audit.Of("identity.signInFailed").ShouldHaveSingleItem().Subject.ShouldBe(signed.User.Id);
        for (var i = 0; i < 4; i++)
        {
            await auth.SignInLocalAsync(new SignInRequest("jdoe", "Wrong-Password-1", _desktop), Ct);
        }

        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Error.Code.Value.ShouldBe("identity.signin.locked");

        // An empty password is never sent (it would be an unauthenticated bind, accepted by most servers).
        var before = _dir.Operations.Count;
        (await auth.SignInLocalAsync(new SignInRequest("asmith", "", _desktop), Ct)).IsSuccess.ShouldBeFalse();
        _dir.Operations.Skip(before).ShouldNotContain(o => o.StartsWith("bind:uid=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IDN_U_032_Wire_client_binds_and_searches_against_an_LDAP_server()
    {
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe", "jdoe@corp.local", Guid.Parse("8c7d1a52-3b0e-4b9a-9d55-0f3b2a1c4e77"));
        await using var server = new TestLdapServer(_dir);
        var provider = await ProviderAsync(settings: Settings() with { Servers = [$"ldap://127.0.0.1:{server.Port}"], Tls = LdapTlsMode.None, AllowInsecure = true });
        var directory = _h.CreateDirectory(new LdapWireConnector());

        var user = (await directory.AuthenticateAsync(null, "jdoe", "Directory-Pass-1", Ct))!.Value.Value;
        user.DisplayName.ShouldBe("John Doe");
        user.Email.ShouldBe("jdoe@corp.local");
        user.ExternalId.ShouldBe("8c7d1a52-3b0e-4b9a-9d55-0f3b2a1c4e77");
        (await directory.AuthenticateAsync(user, "jdoe", "nope-nope-nope", Ct))!.Value.Error.Code.Value.ShouldBe("identity.signin.invalid_credentials");
        provider.Ldap!.Tls.ShouldBe(LdapTlsMode.None);
    }

    [Fact]
    public async Task IDN_U_033_JIT_provisioning_creates_a_directory_user_with_its_attributes()
    {
        var guid = Guid.NewGuid();
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe", "jdoe@corp.local", guid);
        _dir.Set("uid=jdoe,ou=people,dc=corp,dc=local", "telephoneNumber", "+33 1 23 45 67 89");
        _dir.Set("uid=jdoe,ou=people,dc=corp,dc=local", "preferredLanguage", "fr-FR");
        var provider = await ProviderAsync();
        var auth = _h.CreateAuthService();

        var signed = (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
        var user = _h.UserDirectory.FindByLogin("jdoe").Value;
        user.Id.ShouldBe(signed.User.Id);
        user.Kind.ShouldBe(UserKind.Person);
        user.AuthSource.ShouldBe(AuthSource.Directory);
        user.ExternalProvider.ShouldBe(provider.Id.ToString());
        user.ExternalId.ShouldBe(guid.ToString());
        user.DisplayName.ShouldBe("John Doe");
        user.Email.ShouldBe("jdoe@corp.local");
        user.Phone.ShouldBe("+33 1 23 45 67 89");
        user.Language.ShouldBe("fr");
        user.Administrator.ShouldBeFalse();
        user.MustChangePassword.ShouldBeFalse();

        // Second sign-in reuses the account (linked by its objectGUID).
        (await auth.SignInLocalAsync(new SignInRequest("JDOE", "Directory-Pass-1", _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>().User.Id.ShouldBe(user.Id);
        _h.UserDirectory.Query(new UserQuery(AuthSource: AuthSource.Directory), new Watchpoint.Kernel.Paging.PageRequest()).Items.Count.ShouldBe(1);

        // A local account with the same login as a directory entry is never taken over by the directory.
        (await _h.UserDirectory.CreateAsync(new NewUser("asmith", "Local Alice"), "Kestrel-Harbor-42!", _system, Ct)).IsSuccess.ShouldBeTrue();
        _dir.AddUser("asmith", "Directory-Pass-2", "Alice Smith");
        (await auth.SignInLocalAsync(new SignInRequest("asmith", "Directory-Pass-2", _desktop), Ct)).Error.Code.Value.ShouldBe("identity.signin.invalid_credentials");
        (await auth.SignInLocalAsync(new SignInRequest("asmith", "Kestrel-Harbor-42!", _desktop), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task IDN_U_034_existingOnly_refuses_unknown_users_and_links_prepared_ones()
    {
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe", guid: Guid.NewGuid());
        _dir.AddUser("asmith", "Directory-Pass-2", "Alice Smith");
        var provider = await ProviderAsync(ProvisioningMode.ExistingOnly);
        var auth = _h.CreateAuthService();

        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Error.Code.Value.ShouldBe("identity.signin.invalid_credentials");
        _h.UserDirectory.FindByLogin("jdoe").IsSuccess.ShouldBeFalse();

        // Prepared by an administrator for this provider: linked at the first sign-in.
        var prepared = (await _h.UserDirectory.CreateAsync(new NewUser("asmith", "Alice", AuthSource: AuthSource.Directory, ExternalProvider: provider.Id.ToString()), null, _system, Ct)).Value;
        var signed = (await auth.SignInLocalAsync(new SignInRequest("asmith", "Directory-Pass-2", _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
        signed.User.Id.ShouldBe(prepared);
        _h.UserDirectory.Get(prepared).Value.DisplayName.ShouldBe("Alice Smith");

        // A directory account of another provider is a conflict, never a takeover.
        var other = (await _h.UserDirectory.CreateAsync(new NewUser("jdoe", "John", AuthSource: AuthSource.Directory, ExternalProvider: Guid.NewGuid().ToString()), null, _system, Ct)).Value;
        (await _h.Directory.AuthenticateAsync(null, "jdoe", "Directory-Pass-1", Ct))!.Value.Error.Code.Value.ShouldBe("identity.external.account_conflict");
        _h.UserDirectory.Get(other).Value.ExternalId.ShouldBeNull();
    }

    [Fact]
    public async Task IDN_U_035_Group_mappings_apply_the_first_matching_template_and_the_user_groups()
    {
        var operators = (await _h.UserDirectory.CreateAsync(new NewUser("tpl-operators", "Operators", Kind: UserKind.Template), null, _system, Ct)).Value;
        var engineers = (await _h.UserDirectory.CreateAsync(new NewUser("tpl-engineers", "Engineers", Kind: UserKind.Template), null, _system, Ct)).Value;
        var groupA = UserGroupId.New();
        var groupB = UserGroupId.New();
        var groupC = UserGroupId.New();
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe");
        const string JDoe = "uid=jdoe,ou=people,dc=corp,dc=local";
        _dir.AddGroup("Engineers", JDoe).AddGroup("Operators", JDoe).AddGroup("Visitors");
        var provider = await ProviderAsync(mappings:
        [
            new DirectoryGroupMapping("CN=Visitors,OU=Groups,DC=corp,DC=local", null, [groupC]),
            new DirectoryGroupMapping("cn=operators, ou=groups, dc=corp, dc=local", operators, [groupA]),
            new DirectoryGroupMapping("cn=Engineers,ou=groups,dc=corp,dc=local", engineers, [groupB, groupA]),
        ]);
        var auth = _h.CreateAuthService();

        var signed = (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();
        var request = _h.MappingTarget.Requests.ShouldHaveSingleItem();
        request.User.ShouldBe(signed.User.Id);
        request.ProviderId.ShouldBe(provider.Id);
        request.TemplateUser.ShouldBe(operators);            // first matching mapping with a template, DNs compared normalised
        request.TemplateGroup.ShouldBe("cn=operators, ou=groups, dc=corp, dc=local");
        request.AddToGroups.ShouldBe([groupA, groupB], ignoreOrder: true);
        request.RemoveFromGroups.ShouldBeEmpty();

        // Left "Operators": its groups are removed at the next sign-in, the remaining mapping's template applies.
        _dir.Remove("cn=Operators,ou=groups,dc=corp,dc=local");
        _dir.AddGroup("Operators");
        _dir.Set(JDoe, "memberOf", "cn=Engineers,ou=groups,dc=corp,dc=local");
        await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct);
        var second = _h.MappingTarget.Requests.Last();
        second.TemplateUser.ShouldBe(engineers);
        second.AddToGroups.ShouldBe([groupB, groupA], ignoreOrder: true);
        second.RemoveFromGroups.ShouldBeEmpty();

        _dir.Set(JDoe, "memberOf", "cn=Visitors,ou=groups,dc=corp,dc=local");
        await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct);
        var third = _h.MappingTarget.Requests.Last();
        third.TemplateUser.ShouldBeNull();
        third.AddToGroups.ShouldBe([groupC]);
        third.RemoveFromGroups.ShouldBe([groupA, groupB], ignoreOrder: true);
    }

    [Fact]
    public async Task IDN_U_191_The_rights_module_is_told_when_nothing_matches_any_more()
    {
        var template = (await _h.UserDirectory.CreateAsync(new NewUser("tpl-guards", "Guards", Kind: UserKind.Template), null, _system, Ct)).Value;
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe").AddGroup("Guards", JDoeDn).AddGroup("Others");
        await ProviderAsync(mappings: [new DirectoryGroupMapping("cn=Guards,ou=groups,dc=corp,dc=local", template, [])]);
        var auth = _h.CreateAuthService();
        await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct);
        _h.MappingTarget.Requests.Last().TemplateUser.ShouldBe(template);

        _dir.Set(JDoeDn, "memberOf", "cn=Others,ou=groups,dc=corp,dc=local");
        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).IsSuccess.ShouldBeTrue();

        _h.MappingTarget.Requests.Count.ShouldBe(2);
        _h.MappingTarget.Requests.Last().ShouldSatisfyAllConditions(r => r.TemplateUser.ShouldBeNull(), r => r.GroupsComplete.ShouldBeTrue());
    }

    [Fact]
    public async Task IDN_U_192_A_failed_group_search_is_no_sign_in_without_groups()
    {
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe").AddGroup("Guards", JDoeDn);
        var group = UserGroupId.New();
        var settings = Settings() with { GroupMembership = LdapGroupMembership.GroupSearch, GroupSearchBase = "ou=nowhere,dc=corp,dc=local", GroupFilter = "(member={dn})" };
        await ProviderAsync(settings: settings, mappings: [new DirectoryGroupMapping("cn=Guards,ou=groups,dc=corp,dc=local", null, [group])]);

        var refused = await _h.CreateAuthService().SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct);

        refused.Error.Code.Value.ShouldBe("identity.directory.unavailable");
        _h.MappingTarget.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task IDN_U_193_Groups_named_in_part_take_nothing_away()
    {
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe").AddGroup("Guards", JDoeDn).AddGroup("Night", JDoeDn);
        var guards = UserGroupId.New();
        var night = UserGroupId.New();
        await ProviderAsync(mappings:
        [
            new DirectoryGroupMapping("cn=Guards,ou=groups,dc=corp,dc=local", null, [guards]),
            new DirectoryGroupMapping("cn=Night,ou=groups,dc=corp,dc=local", null, [night]),
        ]);
        var auth = _h.CreateAuthService();
        await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct);

        // Active Directory: a part of a long list.
        _dir.Unset(JDoeDn, "memberOf").Set(JDoeDn, "memberOf;range=0-1499", "cn=Guards,ou=groups,dc=corp,dc=local");
        await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct);
        _h.MappingTarget.Requests.Last().ShouldSatisfyAllConditions(
            r => r.GroupsComplete.ShouldBeFalse(), r => r.AddToGroups.ShouldBe([guards]), r => r.RemoveFromGroups.ShouldBeEmpty());

        // The whole list again: what was put off is done now.
        _dir.Unset(JDoeDn, "memberOf;range=0-1499").Set(JDoeDn, "memberOf", "cn=Guards,ou=groups,dc=corp,dc=local");
        await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct);
        _h.MappingTarget.Requests.Last().RemoveFromGroups.ShouldBe([night]);
    }

    [Fact]
    public async Task IDN_U_194_A_deleted_provider_takes_what_its_mappings_gave()
    {
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe").AddGroup("Guards", JDoeDn);
        var group = UserGroupId.New();
        var provider = await ProviderAsync(mappings: [new DirectoryGroupMapping("cn=Guards,ou=groups,dc=corp,dc=local", null, [group])]);
        var signed = (await _h.CreateAuthService().SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>();

        (await _h.Providers.DeleteAsync(provider.Id, _system, Ct)).IsSuccess.ShouldBeTrue();

        _h.MappingTarget.Requests.Count.ShouldBe(2);
        _h.MappingTarget.Requests.Last().ShouldSatisfyAllConditions(
            r => r.User.ShouldBe(signed.User.Id), r => r.TemplateUser.ShouldBeNull(), r => r.AddToGroups.ShouldBeEmpty(), r => r.RemoveFromGroups.ShouldBe([group]));
    }

    [Fact]
    public async Task IDN_U_036_Nested_groups_use_the_matching_rule_in_chain()
    {
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe");
        const string JDoe = "uid=jdoe,ou=people,dc=corp,dc=local";
        _dir.AddGroup("Shift-A", JDoe).AddGroup("Operators", "cn=Shift-A,ou=groups,dc=corp,dc=local").AddGroup("Others");
        var group = UserGroupId.New();
        await ProviderAsync(
            settings: Settings() with { GroupMembership = LdapGroupMembership.NestedMemberOf, GroupSearchBase = "ou=groups,dc=corp,dc=local" },
            mappings: [new DirectoryGroupMapping("cn=Operators,ou=groups,dc=corp,dc=local", null, [group])]);
        var auth = _h.CreateAuthService();

        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).IsSuccess.ShouldBeTrue();
        _dir.Operations.ShouldContain("search:(member:1.2.840.113556.1.4.1941:=" + LdapEscaping.EscapeFilterValue(JDoe) + ")");
        _h.MappingTarget.Requests.ShouldHaveSingleItem().AddToGroups.ShouldBe([group]);

        // The same through the wire encoding (extensible match, RFC 4511 §4.5.1.7).
        LdapFilter.Parse("(member:1.2.840.113556.1.4.1941:=cn=x)").ShouldBeOfType<LdapFilter.Extensible>().MatchingRule.ShouldBe("1.2.840.113556.1.4.1941");
    }

    [Fact]
    public async Task IDN_U_037_Failover_to_the_second_server()
    {
        _h.Ldap.Servers.Clear();
        _h.Ldap.Servers["ldaps://dc1.corp.local:636"] = null;
        _h.Ldap.Servers["ldaps://dc2.corp.local:636"] = _dir;
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe");
        await ProviderAsync(settings: Settings() with { Servers = [Server1, Server2] });
        using var logs = new LogCollector();
        using var loggers = new LoggerFactory([logs]);
        var auth = _h.CreateAuthService(directory: _h.CreateDirectory(_h.Ldap, loggers.CreateLogger<LdapAuthenticator>()));

        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).IsSuccess.ShouldBeTrue();
        _h.Ldap.Connections.ShouldBe(["ldaps://dc1.corp.local:636", "ldaps://dc2.corp.local:636"]);
        logs.Entries.ShouldContain(e => e.EventId == 2761);

        // A wrong password is not retried on the next server.
        _h.Ldap.Connections.Clear();
        _h.Ldap.Servers["ldaps://dc1.corp.local:636"] = _dir;
        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Wrong-Password-1", _desktop), Ct)).IsSuccess.ShouldBeFalse();
        _h.Ldap.Connections.ShouldBe(["ldaps://dc1.corp.local:636"]);
    }

    [Fact]
    public async Task IDN_U_038_Unreachable_directory_gives_directory_unavailable()
    {
        _h.Ldap.Servers.Clear();
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe");
        await ProviderAsync(settings: Settings() with { Servers = [Server1, Server2] });
        var auth = _h.CreateAuthService();

        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Error.Code.Value.ShouldBe("identity.directory.unavailable");

        // Known directory user, directory down: unavailable too, and nothing counts for the lockout.
        _h.Ldap.Servers["ldaps://dc1.corp.local:636"] = _dir;
        var user = (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Value.ShouldBeOfType<SignInOutcome.Signed>().User;
        _h.Ldap.Servers.Clear();
        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Error.Code.Value.ShouldBe("identity.directory.unavailable");
        _h.Audit.Of("identity.signInFailed").ShouldBeEmpty();

        // A service account the directory refuses is a configuration problem: unavailable, not invalid_credentials.
        _h.Ldap.Servers["ldaps://dc1.corp.local:636"] = _dir;
        _dir.AddEntry(ServiceDn, "rotated-elsewhere", ("objectClass", "person"));
        (await auth.SignInLocalAsync(new SignInRequest("jdoe", "Directory-Pass-1", _desktop), Ct)).Error.Code.Value.ShouldBe("identity.directory.unavailable");
        user.ShouldNotBeNull();
    }

    [Fact]
    public async Task IDN_U_039_Insecure_transport_is_refused_unless_explicitly_allowed()
    {
        var plain = Settings() with { Servers = ["ldap://dc1.corp.local:389"], Tls = LdapTlsMode.None };
        var refused = await _h.Providers.CreateAsync(Draft(plain), ServicePassword, _system, Ct);
        refused.Error.FieldErrors.ShouldContain(f => f.Path == "/ldap/tls" && f.Code.Value == "identity.provider.insecure_transport");
        (await _h.Providers.CreateAsync(Draft(plain with { AllowInsecure = true }), ServicePassword, _system, Ct)).IsSuccess.ShouldBeTrue();

        // The scheme must match the mode: ldaps:// is TLS from the first byte; ldap:// is StartTLS or (allowed) none.
        (await _h.Providers.ValidateAsync(Draft(Settings() with { Servers = ["ldap://dc1:389"] }), true, Ct)).Error.FieldErrors.ShouldContain(f => f.Path == "/ldap/servers/0");
        (await _h.Providers.ValidateAsync(Draft(Settings() with { Servers = ["ldaps://dc1:636"], Tls = LdapTlsMode.StartTls }), true, Ct)).Error.FieldErrors.ShouldContain(f => f.Path == "/ldap/servers/0");
        (await _h.Providers.ValidateAsync(Draft(Settings() with { Servers = ["ldap://dc1:389"], Tls = LdapTlsMode.StartTls }), true, Ct)).IsSuccess.ShouldBeTrue();

        // Certificates (the real wire client): system trust refuses a private CA, the configured CA accepts it,
        // the host name must match, and a pin must match the server key.
        using var ca = CreateCa();
        using var serverCert = CreateServerCertificate(ca, "localhost");
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe");
        await using var ldaps = new TestLdapServer(_dir, serverCert, ldaps: true);
        await using var startTls = new TestLdapServer(_dir, serverCert);
        var caPem = ca.ExportCertificatePem();
        var pin = Convert.ToBase64String(SHA256.HashData(serverCert.PublicKey.ExportSubjectPublicKeyInfo()));
        var connector = new LdapWireConnector();
        var tls = Settings() with { Servers = [$"ldaps://localhost:{ldaps.Port}"] };

        await Should.ThrowAsync<LdapTransportException>(() => connector.ConnectAsync(new Uri($"ldaps://localhost:{ldaps.Port}"), tls, Ct));
        await using (var ok = await connector.ConnectAsync(new Uri($"ldaps://localhost:{ldaps.Port}"), tls with { CaCertificatePem = caPem }, Ct))
        {
            (await ok.BindAsync("uid=jdoe,ou=people,dc=corp,dc=local", "Directory-Pass-1", Ct)).ShouldBe(0);
        }

        await Should.ThrowAsync<LdapTransportException>(() => connector.ConnectAsync(new Uri($"ldaps://127.0.0.1:{ldaps.Port}"), tls with { CaCertificatePem = caPem }, Ct));
        await using (await connector.ConnectAsync(new Uri($"ldaps://localhost:{ldaps.Port}"), tls with { CaCertificatePem = caPem, CertificatePin = pin }, Ct))
        {
        }

        var wrongPin = Convert.ToBase64String(SHA256.HashData(ca.PublicKey.ExportSubjectPublicKeyInfo()));
        await Should.ThrowAsync<LdapTransportException>(() => connector.ConnectAsync(new Uri($"ldaps://localhost:{ldaps.Port}"), tls with { CaCertificatePem = caPem, CertificatePin = wrongPin }, Ct));

        // StartTLS: the bind only happens on the upgraded stream.
        var starttls = Settings() with { Tls = LdapTlsMode.StartTls, CaCertificatePem = caPem };
        await using (var upgraded = await connector.ConnectAsync(new Uri($"ldap://localhost:{startTls.Port}"), starttls, Ct))
        {
            (await upgraded.BindAsync("uid=jdoe,ou=people,dc=corp,dc=local", "Directory-Pass-1", Ct)).ShouldBe(0);
        }

        await Should.ThrowAsync<LdapTransportException>(() => connector.ConnectAsync(new Uri($"ldap://localhost:{startTls.Port}"), starttls with { CaCertificatePem = null }, Ct));
    }

    [Fact]
    public async Task IDN_U_040_Directory_users_have_no_local_password()
    {
        var provider = await ProviderAsync();
        (await _h.UserDirectory.CreateAsync(new NewUser("jdoe", "John", AuthSource: AuthSource.Directory, ExternalProvider: provider.Id.ToString()), "LocalPassword123!", _system, Ct))
            .Error.Code.Value.ShouldBe("identity.user.external_account");
        var id = (await _h.UserDirectory.CreateAsync(new NewUser("jdoe", "John", AuthSource: AuthSource.Directory, ExternalProvider: provider.Id.ToString()), null, _system, Ct)).Value;

        (await _h.UserDirectory.SetPasswordAsync(id, "LocalPassword123!", false, _system, Ct)).Error.Code.Value.ShouldBe("identity.user.external_account");
        (await _h.UserDirectory.ChangeOwnPasswordAsync(id, "anything-at-all", "LocalPassword123!", null, Ct)).Error.Code.Value.ShouldBe("identity.user.external_account");

        // A local account moved to the directory loses its local password: the old one no longer signs in.
        var local = (await _h.UserDirectory.CreateAsync(new NewUser("asmith", "Alice"), "LocalPassword123!", _system, Ct)).Value;
        var version = _h.UserDirectory.Get(local).Value.Version;
        (await _h.UserDirectory.UpdateAsync(local, new UserUpdate(AuthSource: AuthSource.Directory, ExternalProvider: provider.Id.ToString()), version, _system, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.CreateAuthService().SignInLocalAsync(new SignInRequest("asmith", "LocalPassword123!", _desktop), Ct)).IsSuccess.ShouldBeFalse();

        // OIDC users cannot use the password sign-in at all.
        await _h.UserDirectory.CreateAsync(new NewUser("ouser", "O", AuthSource: AuthSource.Oidc, ExternalProvider: Guid.NewGuid().ToString()), null, _system, Ct);
        (await _h.CreateAuthService().SignInLocalAsync(new SignInRequest("ouser", "LocalPassword123!", _desktop), Ct)).Error.Code.Value.ShouldBe("identity.signin.invalid_credentials");
    }

    [Fact]
    public async Task IDN_U_049_Provider_secrets_are_kept_in_the_vault()
    {
        var provider = await ProviderAsync();
        provider.HasSecret.ShouldBeTrue();
        var stored = _h.Vault.All.ShouldHaveSingleItem();
        stored.Owner.ShouldBe(new Secrets.Contracts.SecretOwner("Identity", provider.Id));
        Encoding.UTF8.GetString(stored.Value).ShouldBe(ServicePassword);
        stored.Name.ShouldStartWith("identity.provider.");

        // Never in the database, never in the model.
        await using (var db = await _h.DbFactory.CreateDbContextAsync(Ct))
        {
            var row = db.IdentityProviders.Single();
            (row.SettingsJson + row.MappingsJson + row.Name).ShouldNotContain(ServicePassword);
            row.SecretId.ShouldNotBeNull();
        }

        provider.ToString().ShouldNotContain(ServicePassword);

        // Read for the bind only, with its purpose; a new secret replaces it; deleting the provider deletes it.
        _dir.AddUser("jdoe", "Directory-Pass-1", "John Doe");
        await _h.Directory.AuthenticateAsync(null, "jdoe", "Directory-Pass-1", Ct);
        _h.Vault.Reads.ShouldContain(r => r.Purpose == "ldap-bind" && r.Caller.EntityId == provider.Id);
        var updated = (await _h.Providers.UpdateAsync(provider.Id, Draft(Settings()), "new-Bind-Password-2", provider.Version, _system, Ct)).Value;
        Encoding.UTF8.GetString(_h.Vault.All.ShouldHaveSingleItem().Value).ShouldBe("new-Bind-Password-2");
        (await _h.Providers.UpdateAsync(provider.Id, Draft(Settings()), null, updated.Version, _system, Ct)).Value.HasSecret.ShouldBeTrue();
        (await _h.Providers.DeleteAsync(provider.Id, _system, Ct)).IsSuccess.ShouldBeTrue();
        _h.Vault.Count.ShouldBe(0);
        _h.Audit.Of("identity.providerChanged").Count().ShouldBe(4);

        // Without a vault a provider with a secret cannot be stored.
        _h.Vault.Unavailable = true;
        (await _h.Providers.CreateAsync(Draft(Settings()), ServicePassword, _system, Ct)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task IDN_U_050_Provider_misconfiguration_is_reported_as_validation_errors()
    {
        var bad = new IdentityProviderDraft(
            Name: "",
            Kind: IdentityProviderKind.Ldap,
            Order: -1,
            Mappings: [new DirectoryGroupMapping("not a dn", null, []), new DirectoryGroupMapping("cn=g,dc=x", UserId.New(), [])],
            Ldap: new LdapProviderSettings(
                Servers: ["http://dc1"],
                Tls: LdapTlsMode.Ldaps,
                BindDn: "svc",
                UserSearchBase: "",
                UserFilter: "(uid=x)",
                GroupMembership: LdapGroupMembership.GroupSearch,
                CaCertificatePem: "-----BEGIN CERTIFICATE-----\nnope\n-----END CERTIFICATE-----",
                CertificatePin: "short",
                GroupFilter: "(member=x"),
            Oidc: new OidcProviderSettings("https://idp", "c"));
        var result = await _h.Providers.ValidateAsync(bad, hasSecret: false, Ct);
        var paths = result.Error.FieldErrors.Select(f => f.Path).ToList();
        paths.ShouldBe([
            "/name", "/order", "/mappings/0/group", "/mappings/0", "/mappings/1/templateUserId", "/oidc",
            "/ldap/servers/0", "/ldap/caCertificatePem", "/ldap/certificatePin", "/ldap/bindDn", "/ldap/userSearchBase",
            "/ldap/userFilter", "/ldap/groupSearchBase", "/ldap/groupFilter", "/secret",
        ], ignoreOrder: true);
        result.Error.Code.Value.ShouldBe("common.validation.failed");

        // OIDC rules.
        var oidc = await _h.Providers.ValidateAsync(new IdentityProviderDraft("IdP", IdentityProviderKind.Oidc,
            Oidc: new OidcProviderSettings("http://idp.example.com", "", ["profile"], new OidcClaimMap([]), ConfidentialClient: true, CallbackUrl: "ftp://x")), false, Ct);
        oidc.Error.FieldErrors.Select(f => f.Path).ShouldBe(["/oidc/issuer", "/oidc/clientId", "/oidc/scopes", "/oidc/claims/login", "/oidc/callbackUrl", "/secret"], ignoreOrder: true);
        (await _h.Providers.ValidateAsync(new IdentityProviderDraft("IdP", IdentityProviderKind.Oidc, Oidc: new OidcProviderSettings("https://idp.example.com/realms/x", "wp")), true, Ct))
            .Error.FieldErrors.ShouldHaveSingleItem().Path.ShouldBe("/secret");   // a public client has no secret

        // Only administrators (or the system) change providers; the kind is fixed.
        var operatorId = (await _h.UserDirectory.CreateAsync(new NewUser("op", "Operator"), "LocalPassword123!", _system, Ct)).Value;
        (await _h.Providers.CreateAsync(Draft(Settings()), ServicePassword, new ChangeContext(operatorId, "api"), Ct)).Error.Code.Value.ShouldBe("identity.user.admin_required");
        var provider = await ProviderAsync();
        (await _h.Providers.UpdateAsync(provider.Id, new IdentityProviderDraft("x", IdentityProviderKind.Oidc, Oidc: new OidcProviderSettings("https://idp", "c")), null, provider.Version, _system, Ct))
            .Error.FieldErrors.ShouldContain(f => f.Path == "/kind");
        (await _h.Providers.UpdateAsync(provider.Id, Draft(Settings()), null, provider.Version + 5, _system, Ct)).Error.Code.Value.ShouldBe("common.version.conflict");
    }

    private static LdapProviderSettings Settings() => new(
        Servers: [Server1],
        Tls: LdapTlsMode.Ldaps,
        BindDn: ServiceDn,
        UserSearchBase: "ou=people,dc=corp,dc=local",
        UserFilter: "(&(objectClass=person)(uid={login}))",
        GroupMembership: LdapGroupMembership.MemberOf);

    private const string JDoeDn = "uid=jdoe,ou=people,dc=corp,dc=local";

    private static IdentityProviderDraft Draft(LdapProviderSettings settings, ProvisioningMode mode = ProvisioningMode.Jit, IReadOnlyList<DirectoryGroupMapping>? mappings = null) =>
        new("Corp directory", IdentityProviderKind.Ldap, Provisioning: mode, Mappings: mappings, Ldap: settings);

    private async Task<IdentityProvider> ProviderAsync(ProvisioningMode mode = ProvisioningMode.Jit, LdapProviderSettings? settings = null, IReadOnlyList<DirectoryGroupMapping>? mappings = null)
    {
        var created = await _h.Providers.CreateAsync(Draft(settings ?? Settings(), mode, mappings), ServicePassword, _system, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? "" : string.Join(", ", created.Error.FieldErrors.Select(f => f.Path + " " + f.Code.Value)));
        return created.Value;
    }

    private static X509Certificate2 CreateCa()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Watchpoint Test CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 CreateServerCertificate(X509Certificate2 ca, string host)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var signed = request.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);

        // SslStream on Linux needs the key in an exportable form it can load.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }
}
