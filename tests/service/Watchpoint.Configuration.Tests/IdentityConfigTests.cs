using System.Runtime.CompilerServices;
using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Xunit;
using static Watchpoint.Configuration.Tests.ConfigHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>Users and identity providers as documents, and who a draft is checked and published for (spec CFG §4, §7, T3.02e).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class IdentityConfigTests
{
    private const string Users = "test.user";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void CFG_U_092_A_user_document_holds_the_whole_account_and_nothing_about_its_password()
    {
        var user = new User(UserId.New(), "Jane.Doe", "Jane Doe", "jane@example.com", "+33 1", "fr", "Europe/Paris", UserKind.Person, true, true, AuthSource.Oidc, "sub-1",
            Guid.NewGuid().ToString(), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 1, 12, 30, 15, TimeSpan.Zero).AddMicroseconds(5),
            new HashSet<ClientKind> { ClientKind.Web, ClientKind.Desktop }, ["ws-1", "ws-2"], new SessionPolicy(3, TimeSpan.FromSeconds(90), TimeSpan.FromHours(8)), MfaPolicy.Required,
            DateTimeOffset.UnixEpoch, true, DateTimeOffset.UnixEpoch, "Night shift", 42);

        var document = IdentityDocuments.Document(user, 7);

        document.Version.ShouldBe(7);
        document.Content.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["login", "displayName", "email", "phone", "language", "timeZone", "kind", "enabled", "administrator", "authSource", "externalId", "externalProvider", "validFrom", "validUntil",
                "allowedClients", "allowedWorkstations", "sessionPolicy", "mfa", "notes"]);
        var back = Change<IdentityChange.SaveUser>(document).User;
        back.AllowedClients!.ShouldBe(user.AllowedClients, ignoreOrder: true);
        back.AllowedWorkstations.ShouldBe(user.AllowedWorkstations);
        (back with { AllowedClients = null, AllowedWorkstations = null }).ShouldBe(new NewUser(user.Login, user.DisplayName, user.Email, user.Phone, user.Language, user.TimeZone, user.Kind, user.Enabled,
            user.Administrator, user.AuthSource, user.ExternalId, user.ExternalProvider, user.ValidFrom, user.ValidUntil, null, null, user.SessionPolicy, user.Mfa, false, user.Notes));

        // What the schema lets through and is no value.
        List<Problem> problems = [];
        IdentityDocuments.ToChange(Entry(new ConfigDocument(document.Ref, 1, Doc("""{"login":"jane","displayName":"Jane","validFrom":"tomorrow"}"""))), problems).ShouldBeNull();
        problems.Select(p => p.Path + ":" + p.Code).ShouldBe(["/validFrom:common.value.invalid_format"]);
    }

    [Fact]
    public void CFG_U_093_A_provider_document_says_that_there_is_a_secret_and_never_which()
    {
        var template = UserId.New();
        var mappings = new[] { new DirectoryGroupMapping("CN=Guards,DC=x", template, [UserGroupId.New()]) };
        var ldap = new LdapProviderSettings(["ldaps://dc1"], LdapTlsMode.Ldaps, "CN=svc", "DC=x", "(uid={login})", LdapGroupMembership.GroupSearch, new LdapAttributeMap("cn", UniqueId: "entryUUID"),
            GroupSearchBase: "OU=g", GroupFilter: "(member={dn})");
        var provider = new IdentityProvider(Guid.NewGuid(), "Directory", IdentityProviderKind.Ldap, true, 5, ProvisioningMode.ExistingOnly, mappings, ldap, null, true, 3);

        var document = IdentityDocuments.Document(provider);

        document.Content.GetProperty("hasSecret").GetBoolean().ShouldBeTrue();
        document.Content.TryGetProperty("secret", out _).ShouldBeFalse();
        document.Content.GetRawText().ShouldNotContain("effective");
        var change = Change<IdentityChange.SaveProvider>(document);
        change.NewSecret.ShouldBeFalse();
        IdentityDocuments.Document(new IdentityProvider(provider.Id, change.Provider.Name, change.Provider.Kind, change.Provider.Enabled, change.Provider.Order, change.Provider.Provisioning,
            change.Provider.Mappings!, change.Provider.Ldap, change.Provider.Oidc, true, 3)).Content.GetRawText().ShouldBe(document.Content.GetRawText());
        change.Provider.Mappings!.Single().UserGroupIds.ShouldBe(mappings[0].UserGroupIds);
        (change.Provider.Ldap! with { Servers = ldap.Servers }).ShouldBe(ldap);
        var oidc = provider with { Kind = IdentityProviderKind.Oidc, Ldap = null, Mappings = [], Oidc = new OidcProviderSettings("https://idp", "wp", ConfidentialClient: true) };
        Change<IdentityChange.SaveProvider>(IdentityDocuments.Document(oidc)).Provider.Oidc.ShouldBe(oidc.Oidc);

        // The templates and groups of the mappings are references.
        var type = new DocumentObjectType(ModuleObjectTypes.Identity.Single(d => d.Type == IdentityDocuments.ProviderType), new FakeSource());
        type.GetReferences(document.Content).ShouldBe([new ConfigObjectRef("identity.user", template.Value), new ConfigObjectRef("rights.userGroup", mappings[0].UserGroupIds[0].Value)]);

        // A secret is a reference into the vault, or an import's placeholder; a text is refused.
        IdentityChange? Read(string secret, List<Problem> problems) => IdentityDocuments.ToChange(Entry(new ConfigDocument(document.Ref, 1, Doc($$"""{"name":"X","kind":"oidc","secret":{{secret}}}"""))), problems);
        List<Problem> found = [];
        Read($$"""{"$secretRef":"{{Guid.NewGuid()}}"}""", found).ShouldBeOfType<IdentityChange.SaveProvider>().NewSecret.ShouldBeTrue();
        Read("""{"$secretRequired":true}""", found).ShouldNotBeNull();
        found.ShouldBeEmpty();
        Read("""{"value":"plain"}""", found).ShouldBeNull();
        found.Single().Path.ShouldBe("/secret");
    }

    [Fact]
    public async Task CFG_U_094_An_approved_or_scheduled_draft_is_published_for_who_asked_not_for_its_owner()
    {
        var rule = new AliceOnly();
        using var h = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = [Users] }, rule);
        var draft = await SharedDraftAsync(h);

        // Bob edits Alice's draft: checked for him, whoever owns it.
        draft.Problems.ShouldBeEmpty();
        draft = await h.Config.SetAsync(draft, Users, 1, EntryOperation.Create, "{}", actor: Bob);
        draft.Problems.Select(p => p.Code).ShouldBe(["test.not_alice"]);
        (await h.Config.Drafts.ValidateAsync(draft.Id, Alice, Ct)).Value.Problems.ShouldBeEmpty();

        // Bob asks, Carol approves: it is still Bob's publish, so Alice's rights do not carry it.
        (await h.Publisher.PublishDraftAsync(draft.Id, Bob, draft.Version, null, null, Ct)).Value.Status.ShouldBe(DraftStatus.AwaitingApproval);
        (await h.Publisher.ApproveAsync(draft.Id, TestIds.User(3), Ct)).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishInvalid);
        h.Store.Versions.ShouldBeEmpty();

        // The same with a publish at a set time; Alice's own goes through, under her name.
        using var timed = new PublishHarness(null, rule);
        draft = await timed.Config.SetAsync(await SharedDraftAsync(timed), Users, 1, EntryOperation.Create, "{}", actor: Alice);
        var at = timed.Time.GetUtcNow().AddHours(1);
        (await timed.Publisher.PublishDraftAsync(draft.Id, Bob, draft.Version, null, at, Ct)).Value.Status.ShouldBe(DraftStatus.Scheduled);
        await timed.Scheduler.FireAsync("draft:" + draft.Id.Value.ToString("D"));
        timed.Store.Versions.ShouldBeEmpty();
        draft = await timed.ReloadAsync(draft);
        draft.Status.ShouldBe(DraftStatus.Open);
        (await timed.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, at, Ct)).Value.Status.ShouldBe(DraftStatus.Scheduled);
        await timed.Scheduler.FireAsync("draft:" + draft.Id.Value.ToString("D"));
        timed.Store.Versions.ShouldHaveSingleItem().Version.Author.ShouldBe(Alice);
    }

    [Fact]
    public async Task CFG_U_098_The_requester_needs_the_right_to_publish_when_the_publish_happens()
    {
        // Scheduled, then the right is taken away: nothing is published, and the draft is open again and says why.
        using var timed = new PublishHarness(null, new AliceOnly());
        var draft = await timed.Config.SetAsync(await timed.Config.NewDraftAsync(), Users, 1, EntryOperation.Create, "{}");
        (await timed.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, timed.Time.GetUtcNow().AddHours(1), Ct)).Value.Status.ShouldBe(DraftStatus.Scheduled);
        timed.Config.Authorizer.Denied.Add((Alice, "config.publish"));
        await timed.Scheduler.FireAsync("draft:" + draft.Id.Value.ToString("D"));
        timed.Store.Versions.ShouldBeEmpty();
        var open = await timed.ReloadAsync(draft);
        open.Status.ShouldBe(DraftStatus.Open);
        var problem = open.Problems.ShouldHaveSingleItem();
        (problem.Code, problem.Args["permission"]).ShouldBe(("common.forbidden", "config.publish"));

        // Given back: published, the note is no obstacle.
        timed.Config.Authorizer.Denied.Clear();
        (await timed.Publisher.PublishDraftAsync(open.Id, Alice, open.Version, null, null, Ct)).Value.Status.ShouldBe(DraftStatus.Published);

        // The same at the approval: the approver's right does not replace the requester's.
        using var h = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = [Users] }, new AliceOnly());
        draft = await h.Config.SetAsync(await h.Config.NewDraftAsync(), Users, 1, EntryOperation.Create, "{}");
        (await h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, null, Ct)).Value.Status.ShouldBe(DraftStatus.AwaitingApproval);
        h.Config.Authorizer.Denied.Add((Alice, "config.publish"));
        (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        (await h.ReloadAsync(draft)).Status.ShouldBe(DraftStatus.AwaitingApproval);
        h.Store.Versions.ShouldBeEmpty();
        h.Config.Authorizer.Denied.Clear();
        (await h.Publisher.ApproveAsync(draft.Id, Bob, Ct)).Value.Status.ShouldBe(DraftStatus.Published);
    }

    [Fact]
    public async Task CFG_U_102_The_publisher_needs_the_edit_permission_of_everything_in_the_draft_and_the_approver_config_approve()
    {
        const string Location = "registry.location";
        using var h = new PublishHarness();
        var draft = await SharedDraftAsync(h);
        draft = await h.Config.SetAsync(draft, Location, 1, EntryOperation.Create, PublishHarness.LocationJson("Lobby"));

        // Bob may publish, but not edit what Alice put into the draft.
        h.Config.Authorizer.Denied.Add((Bob, "config.registry.edit"));
        (await h.Publisher.PublishDraftAsync(draft.Id, Bob, draft.Version, null, null, Ct)).Error.Args["permission"].ShouldBe("config.registry.edit");
        h.Store.Versions.ShouldBeEmpty();
        (await h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, null, Ct)).Value.Status.ShouldBe(DraftStatus.Published);

        // Approving is a permission of its own, and nobody who made the draft approves it.
        using var four = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = [Location] });
        draft = await SharedDraftAsync(four);
        draft = await four.Config.SetAsync(draft, Location, 1, EntryOperation.Create, PublishHarness.LocationJson("Lobby"), actor: Bob);
        (await four.Publisher.PublishDraftAsync(draft.Id, Bob, draft.Version, null, null, Ct)).Value.Status.ShouldBe(DraftStatus.AwaitingApproval);
        foreach (var maker in new[] { Alice, Bob })
        {
            (await four.Publisher.ApproveAsync(draft.Id, maker, Ct)).Error.Code.Value.ShouldBe(ConfigurationErrors.ApprovalSelfForbidden);
            (await four.Publisher.RejectAsync(draft.Id, maker, "no", Ct)).Error.Code.Value.ShouldBe(ConfigurationErrors.ApprovalSelfForbidden);
        }

        var carol = TestIds.User(3);
        four.Config.Authorizer.Denied.Add((carol, "config.approve"));
        (await four.Publisher.ApproveAsync(draft.Id, carol, Ct)).Error.Args["permission"].ShouldBe("config.approve");
        four.Config.Authorizer.Denied.Clear();
        four.Config.Authorizer.Denied.UnionWith([(carol, "config.publish"), (carol, "config.registry.edit")]);
        (await four.Publisher.ApproveAsync(draft.Id, carol, Ct)).Value.Status.ShouldBe(DraftStatus.Published);
    }

    [Fact]
    public async Task CFG_U_095_A_collaborator_may_publish_what_the_owner_may_not()
    {
        var rule = new AliceOnly();
        using var h = new PublishHarness(null, rule);
        var draft = await h.Config.NewDraftAsync(Bob);
        draft = (await h.Config.Drafts.AddCollaboratorAsync(draft.Id, Bob, draft.Version, Alice, Ct)).Value;
        draft = await h.Config.SetAsync(draft, Users, 1, EntryOperation.Create, "{}", actor: Bob);

        (await h.Publisher.PublishDraftAsync(draft.Id, Alice, draft.Version, null, null, Ct)).Value.Status.ShouldBe(DraftStatus.Published);

        h.Store.Versions.ShouldHaveSingleItem().Version.Author.ShouldBe(Alice);
    }

    [Fact]
    public async Task CFG_U_096_A_rule_on_the_whole_draft_is_checked_at_every_change_and_reported_once()
    {
        var rule = new AliceOnly { MaxEntries = 1 };
        var h = new ConfigHarness(null, true, rule);
        var draft = await h.SetAsync(await h.NewDraftAsync(), Users, 1, EntryOperation.Create, "{}");
        draft.Problems.ShouldBeEmpty();

        draft = await h.SetAsync(draft, Users, 2, EntryOperation.Create, "{}");
        draft = await h.SetAsync(draft, "registry.location", 3, EntryOperation.Create, PublishHarness.LocationJson("Lobby"));
        draft.Problems.ShouldHaveSingleItem().ShouldBe(new Problem(ProblemSeverity.Error, "test.too_many", new Dictionary<string, object?>(), null, null, []));

        // It goes with the entry that broke it, although only the entry removed is checked again.
        draft = (await h.Drafts.RemoveEntryAsync(draft.Id, Alice, draft.Version, draft.Entries.First(e => e.Ref == Ref(Users, 1)).EntryId, Ct)).Value;
        draft.Problems.ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_097_The_secrets_of_a_draft_go_with_its_publish()
    {
        using var h = new PublishHarness();
        var draft = await h.DraftAsync(("integrations.connection", 1, EntryOperation.Create, """{"name":{"default":"X"},"package":"p","settings":{"password":{"$secret":"hunter2"}}}""", null));
        h.Config.Vault.Secrets.Count.ShouldBe(1);

        // A publish that fails keeps them for the next one.
        h.Appliers["Integrations"].RefuseWith = "integrations.connection.not_found";
        (await h.PublishAsync(draft)).IsSuccess.ShouldBeFalse();
        h.Config.Vault.Secrets.Count.ShouldBe(1);

        var next = await h.DraftAsync(("integrations.connection", 2, EntryOperation.Create, """{"name":{"default":"Y"},"package":"p","settings":{"password":{"$secret":"hunter3"}}}""", null));
        (await h.PublishAsync(next)).IsSuccess.ShouldBeTrue();
        h.Config.Vault.Secrets.Values.Select(s => s.Value).ShouldBe(["hunter2"]);
    }

    private static async Task<Draft> SharedDraftAsync(PublishHarness h)
    {
        var draft = await h.Config.NewDraftAsync(Alice);
        return (await h.Config.Drafts.AddCollaboratorAsync(draft.Id, Alice, draft.Version, Bob, Ct)).Value;
    }

    private static DraftEntry Entry(ConfigDocument document) => new(Guid.NewGuid(), document.Ref, EntryOperation.Update, document.Version, document.Content, default);

    private static T Change<T>(ConfigDocument document)
        where T : IdentityChange
    {
        List<Problem> problems = [];
        var change = IdentityDocuments.ToChange(Entry(document), problems);
        problems.ShouldBeEmpty();
        return change.ShouldBeOfType<T>();
    }

    /// <summary>A type with a rule on who changes it (only Alice) and one on all its entries (at most <see cref="MaxEntries"/>).</summary>
    private sealed class AliceOnly : IConfigurableObjectType
    {
        public int MaxEntries { get; init; } = int.MaxValue;

        public string Type => Users;

        public string Module => "Test";

        public JsonElement? Schema => null;

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted("config.publish");

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => Task.FromResult<ConfigDocument?>(null);

        public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<Problem>>(draft.Actor == Alice ? [] : [Error("test.not_alice")]);

        public ValueTask<IReadOnlyList<Problem>> ValidateDraftAsync(IDraftView draft, CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<Problem>>(draft.Entries.Count(e => e.Ref.Type == Users) > MaxEntries ? [Error("test.too_many")] : []);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];

        private static Problem Error(string code) => new(ProblemSeverity.Error, code, new Dictionary<string, object?>(), null, null, []);
    }
}
