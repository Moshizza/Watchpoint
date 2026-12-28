using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Ids;
using Xunit;
using static Watchpoint.Configuration.Tests.ApiHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>The configuration REST API over the services on fakes (spec CFG §6.1, §7–§10; T3.02d).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class ApiTests
{
    private const string Location = "registry.location";
    private static IReadOnlyList<string> FieldsOf(JsonElement answer) => [.. answer.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    private static readonly UserId Alice = ConfigHarness.Alice;
    private static readonly UserId Bob = ConfigHarness.Bob;

    private static Guid L(long n) => ConfigHarness.Id(n);

    private static object LocationEntry(long n, string operation, long? baseVersion, string? name) => new
    {
        @ref = new { type = Location, id = L(n) },
        operation,
        baseVersion,
        content = name is null ? null : (object)new { name = new { @default = name }, kind = "zone" },
    };

    private static async Task<(Guid Id, long Version)> CreateDraftAsync(HttpClient client, string name = "Night work")
    {
        var created = await SendAsync(client, HttpMethod.Post, "/api/v1/drafts", null, new { name });
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = await ReadAsync(created);
        return (body.GetProperty("id").GetGuid(), ETag(created));
    }

    private static async Task<long> SetLocationAsync(HttpClient client, Guid draft, long version, long n, string operation, long? baseVersion, string? name)
    {
        var set = await SendAsync(client, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", version, LocationEntry(n, operation, baseVersion, name));
        set.StatusCode.ShouldBe(HttpStatusCode.OK, await set.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return ETag(set);
    }

    [Fact]
    public async Task CFG_U_141_Diffs_conflicts_and_versions_bring_the_names_of_the_objects_in_them()
    {
        await using var h = await StartAsync();
        foreach (var (n, name) in new[] { (1L, "Building A"), (2L, "Building B"), (3L, "Vault") })
        {
            h.Publish.LiveLocation(n, name);
        }

        h.Publish.LiveLocation(4, "Hall", parent: 1);
        h.Config.Authorizer.DeniedObjects.Add(("config.registry.view", ConfigHarness.Ref(Location, 3)));
        var alice = h.Client();
        static object Child(long n, string operation, long? baseVersion, string name, long parent) => new
        {
            @ref = new { type = Location, id = L(n) },
            operation,
            baseVersion,
            content = new { name = new { @default = name }, kind = "zone", parentId = L(parent) },
        };
        static Dictionary<Guid, (string, bool)> Names(JsonElement body) =>
            body.GetProperty("names").EnumerateObject().ToDictionary(p => Guid.Parse(p.Name), p => (p.Value.GetProperty("name").GetString()!, p.Value.GetProperty("deleted").GetBoolean()));

        // A new location goes by the name the draft gives it; one the reader may not see has no name.
        var (draft, version) = await CreateDraftAsync(alice);
        version = await SetLocationAsync(alice, draft, version, 5, "create", null, "Annex");
        var set = await SendAsync(alice, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", version, Child(4, "update", 1, "Main hall", 5));
        set.StatusCode.ShouldBe(HttpStatusCode.OK);
        var entryId = (await ReadAsync(set)).GetProperty("entry").GetProperty("entryId").GetGuid();
        var diff = await ReadAsync(await alice.GetAsync($"/api/v1/drafts/{draft}/diff", TestContext.Current.CancellationToken));
        Names(diff).ShouldBe(new Dictionary<Guid, (string, bool)> { [L(5)] = ("Annex", false), [L(4)] = ("Main hall", false), [L(1)] = ("Building A", false) }, ignoreOrder: true);

        // Somebody else moves it meanwhile: the person chooses between names.
        h.Publish.LiveLocation(4, "Hall", version: 2, parent: 3);
        var rebased = await ReadAsync(await SendAsync(alice, HttpMethod.Post, $"/api/v1/drafts/{draft}/entries/{entryId}/rebase", ETag(set), new { }));
        rebased.GetProperty("conflicts").EnumerateArray().Select(c => c.GetString()).ShouldContain("/parentId");
        Names(rebased).ShouldBe(new Dictionary<Guid, (string, bool)> { [L(4)] = ("Main hall", false) }, ignoreOrder: true);
    }

    [Fact]
    public async Task CFG_U_142_A_version_names_its_objects_as_they_were_and_what_they_refer_to_as_it_is()
    {
        await using var h = await StartAsync();
        var alice = h.Client();
        h.Publish.LiveLocation(1, "Building A");
        (await h.Publish.PublishAsync(await h.Publish.DraftAsync((Location, 2, EntryOperation.Create, PublishHarness.LocationJson("Hall", parent: 1), null)))).IsSuccess.ShouldBeTrue();
        (await h.Publish.PublishAsync(await h.Publish.DraftAsync((Location, 2, EntryOperation.Update, PublishHarness.LocationJson("Lobby", parent: 1), 1)))).IsSuccess.ShouldBeTrue();
        h.Publish.LiveLocation(1, "Tower", version: 2);

        var names = (await ReadAsync(await alice.GetAsync("/api/v1/config/versions/1", TestContext.Current.CancellationToken))).GetProperty("names");
        names.EnumerateObject().ToDictionary(p => Guid.Parse(p.Name), p => p.Value.GetProperty("name").GetString())
            .ShouldBe(new Dictionary<Guid, string?> { [L(2)] = "Hall", [L(1)] = "Tower" }, ignoreOrder: true);
    }

    [Fact]
    public async Task CFG_U_071_Draft_API_round_trip_with_draft_versions()
    {
        await using var h = await StartAsync();
        h.Publish.LiveLocation(1, "Hall");
        var alice = h.Client();

        var (draft, v1) = await CreateDraftAsync(alice);
        (await CodeAsync(await SendAsync(alice, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", null, LocationEntry(1, "update", 1, "Hall B"))))
            .ShouldBe("common.version.required");

        var set = await SendAsync(alice, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", v1, LocationEntry(1, "update", 1, "Hall B"));
        set.StatusCode.ShouldBe(HttpStatusCode.OK);
        var v2 = ETag(set);
        v2.ShouldBeGreaterThan(v1);
        var result = await ReadAsync(set);
        var entryId = result.GetProperty("entry").GetProperty("entryId").GetGuid();
        result.GetProperty("entry").GetProperty("operation").GetString().ShouldBe("update");
        result.GetProperty("draft").GetProperty("version").GetInt64().ShouldBe(v2);

        // A second editor with the version it read first loses (CFG §5 optimistic concurrency).
        var stale = await SendAsync(alice, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", v1, LocationEntry(2, "create", null, "Annex"));
        stale.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await CodeAsync(stale)).ShouldBe("common.version.conflict");

        var got = await alice.GetAsync($"/api/v1/drafts/{draft}", TestContext.Current.CancellationToken);
        ETag(got).ShouldBe(v2);
        var dto = await ReadAsync(got);
        dto.GetProperty("status").GetString().ShouldBe("open");
        dto.GetProperty("entries").GetArrayLength().ShouldBe(1);
        dto.GetProperty("entries")[0].TryGetProperty("content", out _).ShouldBeFalse();

        var entry = await ReadAsync(await alice.GetAsync($"/api/v1/drafts/{draft}/entries/{entryId}", TestContext.Current.CancellationToken));
        entry.GetProperty("content").GetProperty("name").GetProperty("default").GetString().ShouldBe("Hall B");

        var overlay = await ReadAsync(await alice.GetAsync($"/api/v1/drafts/{draft}/objects/{Location}/{L(1)}", TestContext.Current.CancellationToken));
        overlay.GetProperty("source").GetString().ShouldBe("draft");
        overlay.GetProperty("document").GetProperty("content").GetProperty("name").GetProperty("default").GetString().ShouldBe("Hall B");
        overlay.GetProperty("liveVersion").GetInt64().ShouldBe(1);
        var untouched = await ReadAsync(await alice.GetAsync($"/api/v1/drafts/{draft}/objects/{Location}/{L(9)}", TestContext.Current.CancellationToken));
        untouched.GetProperty("source").GetString().ShouldBe("missing");

        // Live moved on meanwhile: the diff says so, against the live document.
        h.Publish.LiveLocation(1, "Hall C", version: 2);
        var whole = await ReadAsync(await alice.GetAsync($"/api/v1/drafts/{draft}/diff", TestContext.Current.CancellationToken));
        FieldsOf(whole).ShouldBe(["hiddenEntries", "items", "names"]);
        var diff = whole.GetProperty("items");
        FieldsOf(diff[0]).ShouldBe(["baseVersion", "changedMeanwhile", "changes", "entryId", "liveVersion", "operation", "ref"]);
        diff.GetArrayLength().ShouldBe(1);
        diff[0].GetProperty("changedMeanwhile").GetBoolean().ShouldBeTrue();
        diff[0].GetProperty("liveVersion").GetInt64().ShouldBe(2);
        var change = diff[0].GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("path").GetString() == "/name/default");
        change.GetProperty("before").GetString().ShouldBe("Hall C");
        change.GetProperty("after").GetString().ShouldBe("Hall B");

        var reverted = await SendAsync(alice, HttpMethod.Delete, $"/api/v1/drafts/{draft}/entries/{entryId}", v2);
        reverted.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadAsync(reverted)).GetProperty("entries").GetArrayLength().ShouldBe(0);

        var mine = await ReadAsync(await alice.GetAsync("/api/v1/drafts?mine=true", TestContext.Current.CancellationToken));
        FieldsOf(mine).ShouldBe(["items"]);
        FieldsOf(mine.GetProperty("items")[0]).ShouldBe(["entryCount", "errors", "id", "name", "owner", "status", "updatedAt", "version", "warnings"]);
        mine.GetProperty("items").EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).ShouldContain(draft);
        (await ReadAsync(await h.Client(Bob).GetAsync("/api/v1/drafts", TestContext.Current.CancellationToken))).GetProperty("items").GetArrayLength().ShouldBe(0);
        (await CodeAsync(await h.Client(Bob).GetAsync($"/api/v1/drafts/{draft}", TestContext.Current.CancellationToken))).ShouldBe("config.draft.not_found");

        (await alice.DeleteAsync($"/api/v1/drafts/{draft}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CodeAsync(await alice.GetAsync($"/api/v1/drafts/{draft}", TestContext.Current.CancellationToken))).ShouldBe("config.draft.not_found");
    }

    [Fact]
    public async Task CFG_U_072_Configuration_endpoints_are_desktop_only_authenticated_and_marked_in_OpenAPI()
    {
        await using var h = await StartAsync();
        static string? NameOf(Microsoft.AspNetCore.Http.Endpoint e) => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>()?.EndpointName;

        // The host of the test also has the endpoints of the API module (users, providers): API-I-027 looks at those.
        string[] own = ["Drafts_", "Versions_", "Locks_", "Config_"];
        var mapped = h.Endpoints.Where(e => own.Any(prefix => NameOf(e)?.StartsWith(prefix, StringComparison.Ordinal) == true)).ToList();
        var configuration = mapped.Where(e => e.Metadata.GetMetadata<ConfigurationEndpointMarker>() is not null).ToList();
        configuration.Count.ShouldBe(mapped.Count);
        var names = configuration.Select(NameOf).ToList();
        names.Count.ShouldBe(30);
        configuration.ShouldAllBe(e => e.Metadata.GetMetadata<AuthenticationRequired>() != null);

        foreach (var kind in new[] { ClientKind.Web, ClientKind.Mobile })
        {
            var refused = await h.Client(Alice, kind).GetAsync("/api/v1/drafts", TestContext.Current.CancellationToken);
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            var problem = await ReadAsync(refused);
            problem.GetProperty("code").GetString().ShouldBe("api.client_kind.not_allowed");
            problem.GetProperty("args").GetProperty("required").GetString().ShouldBe("desktop");
            (await SendAsync(h.Client(Alice, kind), HttpMethod.Post, "/api/v1/config/export", null, new { types = new[] { Location } })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        (await h.Server.CreateClient().GetAsync("/api/v1/drafts", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // The committed OpenAPI document lists every configuration operation with x-wp-config (the generated client is built from it).
        using var openApi = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "src/ui/packages/api-client/openapi/v1.json"), TestContext.Current.CancellationToken));
        var operations = openApi.RootElement.GetProperty("paths").EnumerateObject().SelectMany(p => p.Value.EnumerateObject())
            .Where(o => o.Value.ValueKind == JsonValueKind.Object && o.Value.TryGetProperty("operationId", out _))
            .ToDictionary(o => o.Value.GetProperty("operationId").GetString()!, o => o.Value);
        foreach (var name in names)
        {
            operations.ShouldContainKey(name!);
            operations[name!].TryGetProperty("x-wp-config", out _).ShouldBeTrue(name);
        }
    }

    [Fact]
    public async Task CFG_U_073_Permissions_per_object_type_are_checked_by_the_services()
    {
        await using var h = await StartAsync();
        var alice = h.Client();
        var (draft, version) = await CreateDraftAsync(alice);
        h.Config.Authorizer.Denied.Add((Alice, "config.registry.edit"));

        var refused = await SendAsync(alice, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", version, LocationEntry(1, "create", null, "Hall"));
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var problem = await ReadAsync(refused);
        problem.GetProperty("code").GetString().ShouldBe("common.forbidden");
        problem.GetProperty("args").GetProperty("permission").GetString().ShouldBe("config.registry.edit");

        // Versions: a caller sees the entries of the types it may view, and nothing without any view permission.
        h.Config.Authorizer.Denied.Clear();
        version = await SetLocationAsync(alice, draft, version, 1, "create", null, "Hall");
        var connection = new
        {
            @ref = new { type = "integrations.connection", id = L(50) },
            operation = "create",
            content = new { name = new { @default = "BMS" }, package = "demo" },
        };
        var withConnection = await SendAsync(alice, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", version, connection);
        withConnection.StatusCode.ShouldBe(HttpStatusCode.OK, await withConnection.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var published = await ReadAsync(await SendAsync(alice, HttpMethod.Post, $"/api/v1/drafts/{draft}/publish", ETag(withConnection), new { comment = "first" }));
        var number = published.GetProperty("version").GetInt64();

        h.Config.Authorizer.Denied.Add((Bob, "config.integrations.view"));
        var detail = await ReadAsync(await h.Client(Bob).GetAsync($"/api/v1/config/versions/{number}", TestContext.Current.CancellationToken));
        detail.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("ref").GetProperty("type").GetString()).ShouldBe([Location]);
        detail.GetProperty("diff").GetArrayLength().ShouldBe(1);
        (await CodeAsync(await h.Client(Bob).GetAsync($"/api/v1/config/versions/{number}/objects/integrations.connection/{L(50)}", TestContext.Current.CancellationToken)))
            .ShouldBe("common.forbidden");

        var carol = TestIds.User(3);
        foreach (var type in h.Config.Types.All)
        {
            h.Config.Authorizer.Denied.Add((carol, type.PermissionFor(ConfigAccess.View).Value));
        }

        (await h.Client(carol).GetAsync("/api/v1/config/versions", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await h.Client(carol).GetAsync($"/api/v1/config/versions/{number}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CFG_U_106_An_approver_reads_a_draft_awaiting_approval_and_only_what_they_may_see()
    {
        await using var h = await StartAsync(new ConfigurationSettings { ApprovalRequiredFor = [Location] });
        var alice = h.Client();
        var bob = h.Client(Bob);
        var (id, v) = await CreateDraftAsync(alice);
        v = await SetLocationAsync(alice, id, v, 1, "create", null, "Hall");
        var connection = new
        {
            @ref = new { type = "integrations.connection", id = L(50) },
            operation = "create",
            content = new { name = new { @default = "BMS" }, package = "demo" },
        };
        v = ETag(await SendAsync(alice, HttpMethod.Put, $"/api/v1/drafts/{id}/entries", v, connection));
        var entries = (await ReadAsync(await alice.GetAsync($"/api/v1/drafts/{id}", TestContext.Current.CancellationToken))).GetProperty("entries").EnumerateArray()
            .ToDictionary(e => e.GetProperty("ref").GetProperty("type").GetString()!, e => e.GetProperty("entryId").GetGuid());
        string[] pages = [$"/api/v1/drafts/{id}", $"/api/v1/drafts/{id}/diff", $"/api/v1/drafts/{id}/entries/{entries[Location]}"];
        async Task NothingAsync(HttpClient client)
        {
            foreach (var page in pages)
            {
                (await CodeAsync(await client.GetAsync(page, TestContext.Current.CancellationToken))).ShouldBe("config.draft.not_found", page);
            }

            (await ReadAsync(await client.GetAsync("/api/v1/drafts", TestContext.Current.CancellationToken))).GetProperty("items").GetArrayLength().ShouldBe(0);
        }

        // Open drafts are nobody else's business.
        await NothingAsync(bob);
        (await SendAsync(alice, HttpMethod.Post, $"/api/v1/drafts/{id}/publish", v, new { comment = "please" })).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        // Awaiting approval: read by who may approve, and by nobody else.
        h.Config.Authorizer.Denied.UnionWith([(Bob, "config.integrations.view"), (TestIds.User(3), "config.approve")]);
        await NothingAsync(h.Client(TestIds.User(3)));
        (await ReadAsync(await bob.GetAsync("/api/v1/drafts", TestContext.Current.CancellationToken))).GetProperty("items")[0].GetProperty("id").GetGuid().ShouldBe(id);
        (await ReadAsync(await bob.GetAsync("/api/v1/drafts?mine=true", TestContext.Current.CancellationToken))).GetProperty("items").GetArrayLength().ShouldBe(0);
        var draft = await ReadAsync(await bob.GetAsync(pages[0], TestContext.Current.CancellationToken));
        draft.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("ref").GetProperty("type").GetString()).ShouldBe([Location]);
        draft.GetProperty("hiddenEntries").GetInt32().ShouldBe(1);
        var diff = await ReadAsync(await bob.GetAsync(pages[1], TestContext.Current.CancellationToken));
        diff.GetProperty("items").GetArrayLength().ShouldBe(1);
        diff.GetProperty("hiddenEntries").GetInt32().ShouldBe(1);
        foreach (var page in pages)
        {
            (await bob.GetStringAsync(page, TestContext.Current.CancellationToken)).ShouldNotContain(L(50).ToString());
        }

        (await CodeAsync(await bob.GetAsync($"/api/v1/drafts/{id}/entries/{entries["integrations.connection"]}", TestContext.Current.CancellationToken))).ShouldBe("config.entry.invalid");
        (await ReadAsync(await alice.GetAsync(pages[0], TestContext.Current.CancellationToken))).GetProperty("hiddenEntries").GetInt32().ShouldBe(0);

        // Reading is all: the draft is not theirs to change, and gone from their list when it is decided.
        (await CodeAsync(await SendAsync(bob, HttpMethod.Put, $"/api/v1/drafts/{id}/entries", ETag(await bob.GetAsync(pages[0], TestContext.Current.CancellationToken)), LocationEntry(1, "create", null, "Mine")))).ShouldBe("config.draft.not_found");
        (await SendAsync(bob, HttpMethod.Post, $"/api/v1/drafts/{id}/reject", null, new { reason = "no" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await NothingAsync(bob);
    }

    [Fact]
    public async Task CFG_U_074_Publish_approval_and_rejection_over_HTTP()
    {
        await using (var direct = await StartAsync())
        {
            var alice = direct.Client();
            var (draft, version) = await CreateDraftAsync(alice);
            version = await SetLocationAsync(alice, draft, version, 1, "create", null, "Hall");
            (await CodeAsync(await SendAsync(alice, HttpMethod.Post, $"/api/v1/drafts/{draft}/publish", null, new { comment = "go" }))).ShouldBe("common.version.required");
            var published = await SendAsync(alice, HttpMethod.Post, $"/api/v1/drafts/{draft}/publish", version, new { comment = "go" });
            published.StatusCode.ShouldBe(HttpStatusCode.OK);
            var outcome = await ReadAsync(published);
            outcome.GetProperty("status").GetString().ShouldBe("published");
            outcome.GetProperty("version").GetInt64().ShouldBe(1);
            direct.Publish.Source.Documents.ShouldContainKey(new ConfigObjectRef(Location, L(1)));
        }

        await using var h = await StartAsync(new ConfigurationSettings { ApprovalRequiredFor = [Location], PublishCommentRequired = true });
        var owner = h.Client();
        var settings = await ReadAsync(await owner.GetAsync("/api/v1/config/settings", TestContext.Current.CancellationToken));
        settings.GetProperty("publishCommentRequired").GetBoolean().ShouldBeTrue();
        settings.GetProperty("approvalRequiredFor").EnumerateArray().Select(t => t.GetString()).ShouldBe([Location]);
        var approver = h.Client(Bob);
        var (id, v) = await CreateDraftAsync(owner);
        v = await SetLocationAsync(owner, id, v, 1, "create", null, "Hall");
        var noComment = await SendAsync(owner, HttpMethod.Post, $"/api/v1/drafts/{id}/publish", v, new { comment = " " });
        noComment.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadAsync(noComment)).GetProperty("errors")[0].GetProperty("path").GetString().ShouldBe("/comment");

        var requested = await SendAsync(owner, HttpMethod.Post, $"/api/v1/drafts/{id}/publish", v, new { comment = "needs a second pair of eyes" });
        requested.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await ReadAsync(requested)).GetProperty("status").GetString().ShouldBe("awaitingApproval");
        (await CodeAsync(await owner.PostAsync($"/api/v1/drafts/{id}/approve", null, TestContext.Current.CancellationToken))).ShouldBe("config.approval.self_forbidden");

        (await SendAsync(approver, HttpMethod.Post, $"/api/v1/drafts/{id}/reject", null, new { reason = " " })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await SendAsync(approver, HttpMethod.Post, $"/api/v1/drafts/{id}/reject", null, new { reason = "wrong kind" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var reopened = await owner.GetAsync($"/api/v1/drafts/{id}", TestContext.Current.CancellationToken);
        var dto = await ReadAsync(reopened);
        dto.GetProperty("status").GetString().ShouldBe("open");
        dto.GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("code").GetString()).ShouldContain("config.approval.rejected");

        (await SendAsync(owner, HttpMethod.Post, $"/api/v1/drafts/{id}/publish", ETag(reopened), new { comment = "again" })).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var approved = await approver.PostAsync($"/api/v1/drafts/{id}/approve", null, TestContext.Current.CancellationToken);
        approved.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadAsync(approved)).GetProperty("status").GetString().ShouldBe("published");
        h.Publish.Source.Documents.ShouldContainKey(new ConfigObjectRef(Location, L(1)));
    }

    [Fact]
    public async Task CFG_U_075_Versions_list_detail_object_at_version_and_rollback_drafts()
    {
        await using var h = await StartAsync();
        var alice = h.Client();
        for (var i = 0; i < 2; i++)
        {
            var (draft, version) = await CreateDraftAsync(alice, "step " + i);
            version = await SetLocationAsync(alice, draft, version, 1, i == 0 ? "create" : "update", i == 0 ? null : 1, i == 0 ? "Hall" : "Hall B");
            (await SendAsync(alice, HttpMethod.Post, $"/api/v1/drafts/{draft}/publish", version, new { comment = "step " + i })).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var list = await ReadAsync(await alice.GetAsync("/api/v1/config/versions?limit=10", TestContext.Current.CancellationToken));
        list.GetProperty("items").EnumerateArray().Select(v => v.GetProperty("version").GetInt64()).ShouldBe([2L, 1L]);
        list.GetProperty("items")[0].GetProperty("comment").GetString().ShouldBe("step 1");

        var detail = await ReadAsync(await alice.GetAsync("/api/v1/config/versions/2", TestContext.Current.CancellationToken));
        detail.GetProperty("version").GetProperty("version").GetInt64().ShouldBe(2);
        detail.GetProperty("diff")[0].GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("path").GetString()).ShouldContain("/name/default");
        (await CodeAsync(await alice.GetAsync("/api/v1/config/versions/99", TestContext.Current.CancellationToken))).ShouldBe("config.version.not_found");

        var atOne = await ReadAsync(await alice.GetAsync($"/api/v1/config/versions/1/objects/{Location}/{L(1)}", TestContext.Current.CancellationToken));
        atOne.GetProperty("name").GetProperty("default").GetString().ShouldBe("Hall");

        var undo = await SendAsync(alice, HttpMethod.Post, "/api/v1/config/versions/2/rollback", null, new { });
        undo.StatusCode.ShouldBe(HttpStatusCode.Created);
        var undoDraft = await ReadAsync(undo);
        undoDraft.GetProperty("entries").GetArrayLength().ShouldBe(1);
        undoDraft.GetProperty("entries")[0].GetProperty("operation").GetString().ShouldBe("update");

        var restore = await ReadAsync(await SendAsync(alice, HttpMethod.Post, "/api/v1/config/versions/1/rollback", null, new { restore = true }));
        var restoreId = restore.GetProperty("id").GetGuid();
        var entryId = restore.GetProperty("entries")[0].GetProperty("entryId").GetGuid();
        var restored = await ReadAsync(await alice.GetAsync($"/api/v1/drafts/{restoreId}/entries/{entryId}", TestContext.Current.CancellationToken));
        restored.GetProperty("content").GetProperty("name").GetProperty("default").GetString().ShouldBe("Hall");
    }

    [Fact]
    public async Task CFG_U_136_Locks_and_versions_carry_the_name_of_the_person()
    {
        const string synoptic = "synoptics.synoptic";
        var type = new DocumentObjectType(new ObjectTypeDefinition(synoptic, "Synoptics", ConfigHarness.Permissions("config.synoptics"), "{}", []) { SupportsSoftLock = true }, new FakeSource());
        await using var h = await StartAsync(null, type);
        var alice = h.Client();
        var bob = h.Client(Bob); // unknown to the users: deleted meanwhile

        var acquired = await ReadAsync(await alice.PostAsync($"/api/v1/config/locks/{synoptic}/{L(7)}", null, TestContext.Current.CancellationToken));
        var seen = await ReadAsync(await bob.GetAsync($"/api/v1/config/locks/{synoptic}/{L(7)}", TestContext.Current.CancellationToken));
        var renewed = await ReadAsync(await alice.PostAsync($"/api/v1/config/locks/{acquired.GetProperty("id").GetGuid()}/renew", null, TestContext.Current.CancellationToken));
        var nameless = await ReadAsync(await bob.PostAsync($"/api/v1/config/locks/{synoptic}/{L(8)}", null, TestContext.Current.CancellationToken));

        new[] { acquired, seen, renewed }.Select(l => l.GetProperty("userName").GetString()).ShouldBe(["Alice Martin", "Alice Martin", "Alice Martin"]);
        (nameless.TryGetProperty("userName", out var none) ? none.GetString() : null).ShouldBeNull();

        var (draft, version) = await CreateDraftAsync(alice, "names");
        version = await SetLocationAsync(alice, draft, version, 1, "create", null, "Hall");
        (await SendAsync(alice, HttpMethod.Post, $"/api/v1/drafts/{draft}/publish", version, new { comment = "names" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        var list = await ReadAsync(await bob.GetAsync("/api/v1/config/versions", TestContext.Current.CancellationToken));
        list.GetProperty("items")[0].GetProperty("authorName").GetString().ShouldBe("Alice Martin");
        var detail = await ReadAsync(await bob.GetAsync("/api/v1/config/versions/1", TestContext.Current.CancellationToken));
        detail.GetProperty("version").GetProperty("authorName").GetString().ShouldBe("Alice Martin");
    }

    [Fact]
    public async Task CFG_U_157_A_lock_taken_again_by_its_holder_is_not_freed_by_a_late_release()
    {
        const string synoptic = "synoptics.synoptic";
        var type = new DocumentObjectType(new ObjectTypeDefinition(synoptic, "Synoptics", ConfigHarness.Permissions("config.synoptics"), "{}", []) { SupportsSoftLock = true }, new FakeSource());
        await using var h = await StartAsync(null, type);
        var alice = h.Client();
        var obj = $"{synoptic}/{L(7)}";
        async Task<Guid> TakeAsync() => (await ReadAsync(await alice.PostAsync($"/api/v1/config/locks/{obj}", null, TestContext.Current.CancellationToken))).GetProperty("id").GetGuid();

        var first = await TakeAsync();
        var second = await TakeAsync();

        var late = await alice.DeleteAsync($"/api/v1/config/locks/{first}", TestContext.Current.CancellationToken);
        late.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await CodeAsync(late)).ShouldBe("config.lock.not_found");
        (await ReadAsync(await alice.GetAsync($"/api/v1/config/locks/{obj}", TestContext.Current.CancellationToken))).GetProperty("id").GetGuid().ShouldBe(second);
        (await alice.DeleteAsync($"/api/v1/config/locks/{second}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await alice.GetAsync($"/api/v1/config/locks/{obj}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task CFG_U_076_Soft_locks_over_HTTP()
    {
        const string synoptic = "synoptics.synoptic";
        var type = new DocumentObjectType(
            new ObjectTypeDefinition(synoptic, "Synoptics", ConfigHarness.Permissions("config.synoptics"), """{"type":"object","required":["name"],"properties":{"name":{"type":"string"}}}""", [])
            {
                SupportsSoftLock = true,
            },
            new FakeSource());
        await using var h = await StartAsync(null, type);
        var alice = h.Client();
        var bob = h.Client(Bob);
        var obj = $"{synoptic}/{L(7)}";

        (await alice.GetAsync($"/api/v1/config/locks/{obj}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var acquired = await alice.PostAsync($"/api/v1/config/locks/{obj}", null, TestContext.Current.CancellationToken);
        acquired.StatusCode.ShouldBe(HttpStatusCode.OK);
        var lockId = (await ReadAsync(acquired)).GetProperty("id").GetGuid();
        (await ReadAsync(await bob.GetAsync($"/api/v1/config/locks/{obj}", TestContext.Current.CancellationToken))).GetProperty("user").GetGuid().ShouldBe(Alice.Value);

        var held = await bob.PostAsync($"/api/v1/config/locks/{obj}", null, TestContext.Current.CancellationToken);
        held.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await CodeAsync(held)).ShouldBe("config.lock.held_by");

        // Bob's draft edit of the locked object is refused; his renew and release of Alice's lock do nothing.
        var (draft, version) = await CreateDraftAsync(bob);
        var edit = new { @ref = new { type = synoptic, id = L(7) }, operation = "create", content = new { name = "Ground floor" } };
        var refused = await SendAsync(bob, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", version, edit);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await CodeAsync(refused)).ShouldBe("config.lock.held_by");
        (await CodeAsync(await bob.PostAsync($"/api/v1/config/locks/{lockId}/renew", null, TestContext.Current.CancellationToken))).ShouldBe("config.lock.not_found");
        (await CodeAsync(await bob.DeleteAsync($"/api/v1/config/locks/{lockId}", TestContext.Current.CancellationToken))).ShouldBe("config.lock.not_found");
        (await alice.GetAsync($"/api/v1/config/locks/{obj}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await alice.PostAsync($"/api/v1/config/locks/{lockId}/renew", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Breaking needs config.locks.break and a reason.
        h.Config.Authorizer.Denied.Add((Bob, "config.locks.break"));
        (await SendAsync(bob, HttpMethod.Post, $"/api/v1/config/locks/{obj}/break", null, new { reason = "urgent" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        h.Config.Authorizer.Denied.Clear();
        (await SendAsync(bob, HttpMethod.Post, $"/api/v1/config/locks/{obj}/break", null, new { reason = "" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await SendAsync(bob, HttpMethod.Post, $"/api/v1/config/locks/{obj}/break", null, new { reason = "urgent" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await SendAsync(bob, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", version, edit)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var mine = (await ReadAsync(await alice.PostAsync($"/api/v1/config/locks/{obj}", null, TestContext.Current.CancellationToken))).GetProperty("id").GetGuid();
        (await alice.DeleteAsync($"/api/v1/config/locks/{mine}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await alice.GetAsync($"/api/v1/config/locks/{obj}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task CFG_U_077_Import_and_export_over_HTTP()
    {
        await using var h = await StartAsync();
        h.Publish.LiveLocation(1, "Hall");
        h.Publish.LiveLocation(2, "Annex");
        var alice = h.Client();

        var exported = await SendAsync(alice, HttpMethod.Post, "/api/v1/config/export", null, new { types = new[] { Location } });
        exported.StatusCode.ShouldBe(HttpStatusCode.OK);
        exported.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
        var bundle = await ReadAsync(exported);
        bundle.GetProperty("format").GetString().ShouldBe("watchpoint.config-bundle");
        bundle.GetProperty("objects").GetArrayLength().ShouldBe(2);

        // Change one object in the bundle: a dry run reports it, the import puts it in a new draft.
        var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(bundle.GetRawText())!;
        var objects = bundle.GetProperty("objects").EnumerateArray().Select(o => JsonSerializer.Deserialize<Dictionary<string, object>>(o.GetRawText())!).ToList();
        var hall = objects.Single(o => o["id"].ToString() == L(1).ToString());
        hall["content"] = new { name = new { @default = "Hall (imported)" }, kind = "zone" };
        var body = new Dictionary<string, object> { ["format"] = edited["format"], ["version"] = edited["version"], ["exportedAt"] = edited["exportedAt"], ["site"] = edited["site"], ["objects"] = objects };

        var dryRun = await ReadAsync(await SendAsync(alice, HttpMethod.Post, "/api/v1/config/import", null, new { bundle = body, mode = "sameSite", dryRun = true }));
        dryRun.GetProperty("updates").GetInt32().ShouldBe(1);
        dryRun.GetProperty("unchanged").GetInt32().ShouldBe(1);
        dryRun.GetProperty("draft").ValueKind.ShouldBe(JsonValueKind.Null);

        var imported = await ReadAsync(await SendAsync(alice, HttpMethod.Post, "/api/v1/config/import", null, new { bundle = body, draftName = "From the other site" }));
        var draft = imported.GetProperty("draft").GetGuid();
        var dto = await ReadAsync(await alice.GetAsync($"/api/v1/drafts/{draft}", TestContext.Current.CancellationToken));
        dto.GetProperty("name").GetProperty("default").GetString().ShouldBe("From the other site");
        dto.GetProperty("entries").GetArrayLength().ShouldBe(1);

        var invalid = await SendAsync(alice, HttpMethod.Post, "/api/v1/config/import", null, new { bundle = new { format = "zip" } });
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await CodeAsync(invalid)).ShouldBe("config.import.invalid_bundle");

        // Tables: CSV export, then an import of the same file changes nothing (dry run with no problems).
        var csv = await alice.GetAsync($"/api/v1/config/tables/{Location}?format=csv&culture=fr", TestContext.Current.CancellationToken);
        csv.StatusCode.ShouldBe(HttpStatusCode.OK);
        csv.Content.Headers.ContentType!.MediaType.ShouldBe("text/csv");
        var bytes = await csv.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        var check = await alice.PostAsync($"/api/v1/config/tables/{Location}?format=csv&dryRun=true", new ByteArrayContent(bytes), TestContext.Current.CancellationToken);
        check.StatusCode.ShouldBe(HttpStatusCode.OK);
        var table = await ReadAsync(check);
        table.GetProperty("rows").GetInt32().ShouldBe(2);
        table.GetProperty("problems").GetArrayLength().ShouldBe(0);
        (await alice.GetAsync($"/api/v1/config/tables/{Location}?format=pdf", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CFG_U_078_Large_drafts_validate_as_a_job()
    {
        await using var h = await StartAsync(new ConfigurationSettings { ValidationChunkSize = 3 });
        var alice = h.Client();
        var (draft, version) = await CreateDraftAsync(alice);
        for (var n = 1; n <= 4; n++)
        {
            version = await SetLocationAsync(alice, draft, version, n, "create", null, "Room " + n);
        }

        var started = await alice.PostAsync($"/api/v1/drafts/{draft}/validate", null, TestContext.Current.CancellationToken);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var job = (await ReadAsync(started)).GetProperty("jobId").GetGuid();
        var jobs = h.Services.GetRequiredService<IJobRegistry>();
        var finished = new TaskCompletionSource<JobInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (jobs.Observe(j =>
        {
            if (j.Id == job && j.Status != JobStatus.Running)
            {
                finished.TrySetResult(j);
            }
        }))
        {
            if (jobs.Find(job) is { Status: not JobStatus.Running } already)
            {
                finished.TrySetResult(already);
            }

            var done = await finished.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            done.Status.ShouldBe(JobStatus.Succeeded);
            done.Result!.Value.GetProperty("entryCount").GetInt32().ShouldBe(4);
        }

        var info = await ReadAsync(await alice.GetAsync($"/api/v1/jobs/{job}", TestContext.Current.CancellationToken));
        info.GetProperty("status").GetString().ShouldBe("succeeded");
        info.GetProperty("result").GetProperty("entryCount").GetInt32().ShouldBe(4);

        await using var small = await StartAsync();
        var client = small.Client();
        var (smallDraft, _) = await CreateDraftAsync(client);
        var validated = await client.PostAsync($"/api/v1/drafts/{smallDraft}/validate", null, TestContext.Current.CancellationToken);
        validated.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadAsync(validated)).GetProperty("errors").GetInt32().ShouldBe(0);
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("global.json not found");
    }
}
