using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Storage;
using Watchpoint.Testing.Containers;
using Xunit;
using RegistryChangeContext = Watchpoint.Registry.Contracts.ChangeContext;

namespace Watchpoint.IntegrationTests.Rights;

/// <summary>
/// Rights copy, translation and drift end to end (spec RGT §15, RGT-I-005…007; T3.05): a node with the configuration and rights
/// modules on PostgreSQL, so an apply is one real configuration version published through the rights applier. The users come
/// from a test directory (the identity module is not part of this node).
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "RGT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class RightsCopyIntegrationTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RGT_I_005_Copy_template_to_a_group_of_50_apply_verify_and_undo()
    {
        var users = new TestDirectory();
        await using var node = await StartAsync("i005", users);
        var actor = users.Add("admin", admin: true);
        var template = users.Add("night operator", UserKind.Template);
        await Store(node).ReplaceAsync(template, [Grant(template, "operate.devices.view"), Grant(template, "alarms.view")], Ct);
        var members = Enumerable.Range(0, 50).Select(i => users.Add("op" + i)).ToList();
        var group = (await Groups(node).CreateAsync(LocalizedName.Of("Night shift"), null, members, [], actor, Ct)).Value;

        var preview = (await Copy(node).PreviewAsync(new CopyRequest(template, [], [group.Id], CopyWhat.Grants, CopyMode.Replace, [], CopyExclusions.Default, "night shift"),
            actor, Ct)).Value;
        preview.Targets.Count.ShouldBe(50);
        preview.TotalAdded.ShouldBe(100);
        var operation = (await Copy(node).ApplyAsync(preview.PreviewId, actor, "night shift", Ct)).Value;

        operation.ConfigVersion.ShouldBeGreaterThan(0);
        foreach (var member in members)
        {
            Store(node).GetGrants(member).Select(g => g.Permission.Value).ShouldBe(["alarms.view", "operate.devices.view"], ignoreOrder: true);
            Store(node).GetGrants(member).ShouldAllBe(g => g.Source is GrantSource.CopiedFrom);
        }

        var version = (await node.Services.GetRequiredService<IVersionService>().GetAsync(operation.ConfigVersion, Ct)).Value;
        version.Entries.Count.ShouldBe(50);
        (await node.ScalarAsync<long>("SELECT COUNT(*) FROM wp_rights.grants", Ct)).ShouldBe(102);
        (await node.ScalarAsync<long>("SELECT COUNT(*) FROM wp_rights.copy_operations", Ct)).ShouldBe(1);

        var undo = (await Copy(node).UndoAsync(operation.Id, actor, Ct)).Value;
        undo.UndoOf.ShouldBe(operation.Id);
        undo.ConfigVersion.ShouldBeGreaterThan(operation.ConfigVersion);
        members.ShouldAllBe(m => Store(node).GetGrants(m).Count == 0);
        (await node.ScalarAsync<long>("SELECT COUNT(*) FROM wp_rights.grants", Ct)).ShouldBe(2);

        // the history survives a restart
        await node.RestartAsync(Ct);
        var history = await Copy(node).HistoryAsync(new CopyHistoryQuery(null, null), new PageRequest(10), Ct);
        history.Items.Select(o => o.Id).ShouldBe([undo.Id, operation.Id]);
        history.Items[1].UndoneBy.ShouldBe(undo.Id);
        members.ShouldAllBe(m => Store(node).GetGrants(m).Count == 0);
    }

    [Fact]
    public async Task RGT_I_006_Copy_with_translation_building_A_to_building_B()
    {
        var users = new TestDirectory();
        await using var node = await StartAsync("i006", users);
        var site = await SeedAsync(node);
        var actor = users.Add("admin", admin: true);
        var source = users.Add("guard A");
        var target = users.Add("guard B");
        await Store(node).ReplaceAsync(source, [Grant(source, "operate.devices.view", new GrantScope(LocationsSubtree: [site.BuildingA]))], Ct);

        var request = new CopyRequest(source, [target], [], CopyWhat.Grants, CopyMode.Replace,
            [new ScopeMapping(ScopeEntityKind.Location, site.BuildingA.Value, site.BuildingB.Value)], CopyExclusions.Default, null);
        var preview = (await Copy(node).PreviewAsync(request, actor, Ct)).Value;
        preview.Warnings.ShouldBeEmpty();
        (await Copy(node).ApplyAsync(preview.PreviewId, actor, null, Ct)).IsSuccess.ShouldBeTrue();

        Store(node).GetGrants(target).Single().Scope.LocationsSubtree.ShouldBe([site.BuildingB]);
        var view = PermissionCode.FromTrusted("operate.devices.view");
        var evaluator = node.Services.GetRequiredService<IRightsEvaluator>();
        var now = DateTimeOffset.UtcNow;
        evaluator.Authorize(target, view, new AuthorizationTarget.Device(site.DoorB), now).Allowed.ShouldBeTrue();
        evaluator.Authorize(target, view, new AuthorizationTarget.Device(site.DoorA), now).Allowed.ShouldBeFalse();
        evaluator.Authorize(source, view, new AuthorizationTarget.Device(site.DoorA), now).Allowed.ShouldBeTrue();
    }

    [Fact]
    public async Task RGT_I_007_Drift_after_the_template_changes()
    {
        var users = new TestDirectory();
        await using var node = await StartAsync("i007", users);
        var actor = users.Add("admin", admin: true);
        var template = users.Add("operator", UserKind.Template);
        var user = users.Add("op");
        await Store(node).ReplaceAsync(template, [Grant(template, "operate.devices.view")], Ct);
        var preview = (await Copy(node).PreviewAsync(new CopyRequest(template, [user], [], CopyWhat.Grants, CopyMode.Replace, [], CopyExclusions.Default, null),
            actor, Ct)).Value;
        var operation = (await Copy(node).ApplyAsync(preview.PreviewId, actor, null, Ct)).Value;
        var drift = node.Services.GetRequiredService<IDriftService>();
        drift.Get(user).ShouldBe(new DriftInfo(DriftStatus.InSync, template, operation.Id, 0, 0, 0));

        await Store(node).ReplaceAsync(template, [.. Store(node).GetGrants(template), Grant(template, "alarms.view")], Ct);

        var changed = drift.Get(user);
        changed.Status.ShouldBe(DriftStatus.TemplateChanged);
        changed.MissingFromTemplate.ShouldBe(1);

        // reapplying brings the user back in sync, and the state is rebuilt after a restart
        var again = (await Copy(node).PreviewReapplyAsync(operation.Id, actor, Ct)).Value;
        again.TotalAdded.ShouldBe(1);
        var reapplied = (await Copy(node).ApplyAsync(again.PreviewId, actor, null, Ct)).Value;
        await node.RestartAsync(Ct);
        node.Services.GetRequiredService<IDriftService>().Get(user).ShouldBe(new DriftInfo(DriftStatus.InSync, template, reapplied.Id, 0, 0, 0));
    }

    [Fact]
    public async Task RGT_I_010_The_grants_decide_what_somebody_who_is_not_an_administrator_publishes()
    {
        var users = new TestDirectory();
        await using var node = await StartAsync("i010", users);
        var site = await SeedAsync(node);
        var manager = users.Add("manager of A");
        var nobody = users.Add("nobody");
        var inA = new GrantScope(LocationsSubtree: [site.BuildingA]);
        await Store(node).ReplaceAsync(manager, [Grant(manager, "config.registry.view", inA), Grant(manager, "config.registry.edit", inA), Grant(manager, "config.publish")], Ct);

        var drafts = node.Services.GetRequiredService<IDraftService>();
        var type = node.Services.GetRequiredService<IConfigObjectTypeRegistry>().Find("registry.device")!;
        async Task<Result<EntryResult>> SetAsync(Draft draft, UserId actor, DeviceId device, LocationId at)
        {
            var live = (await type.LoadAsync(device.Value, Ct))!;
            var content = JsonNode.Parse(live.Content.GetRawText())!.AsObject();
            content["locationId"] = at.Value.ToString("D");
            content["name"] = new JsonObject { ["default"] = "Renamed" };
            return await drafts.SetEntryAsync(draft.Id, actor, draft.Version, new EntryRequest(live.Ref, EntryOperation.Update, live.Version, JsonSerializer.SerializeToElement(content)), Ct);
        }

        var draft = (await drafts.CreateAsync(LocalizedName.Of("A"), manager, Ct)).Value;
        (await SetAsync(draft, manager, site.DoorB, site.BuildingB)).Error.Code.Value.ShouldBe("common.forbidden");
        (await SetAsync(draft, manager, site.DoorB, site.BuildingA)).Error.Code.Value.ShouldBe("common.forbidden");
        (await SetAsync(draft, manager, site.DoorA, site.BuildingB)).Error.Code.Value.ShouldBe("common.forbidden");
        var theirs = (await drafts.CreateAsync(LocalizedName.Of("N"), nobody, Ct)).Value;
        (await SetAsync(theirs, nobody, site.DoorA, site.BuildingA)).Error.Code.Value.ShouldBe("common.forbidden");

        draft = (await SetAsync(draft, manager, site.DoorA, site.BuildingA)).Value.Draft;
        var publisher = node.Services.GetRequiredService<IDraftPublisher>();

        // The rights are checked again when the draft is published.
        var grants = Store(node).GetGrants(manager);
        await Store(node).ReplaceAsync(manager, [Grant(manager, "config.publish")], Ct);
        (await publisher.PublishDraftAsync(draft.Id, manager, draft.Version, null, null, Ct)).Error.Args["permission"].ShouldBe("config.registry.edit");
        await Store(node).ReplaceAsync(manager, [.. grants], Ct);

        (await publisher.PublishDraftAsync(draft.Id, manager, draft.Version, null, null, Ct)).Value.Status.ShouldBe(DraftStatus.Published);
        node.Services.GetRequiredService<IRegistryReader>().GetDevice(site.DoorA).Value.DisplayName!.Default.ShouldBe("Renamed");
    }

    [Fact]
    public async Task RGT_I_011_Direct_registry_writes_over_HTTP_stay_in_the_part_of_the_site_the_grant_covers()
    {
        var users = new TestDirectory();
        await using var node = await StartAsync("i011", users);
        var site = await SeedAsync(node);
        var manager = users.Add("manager of A");
        await Store(node).ReplaceAsync(manager, [Grant(manager, "config.registry.edit", new GrantScope(LocationsSubtree: [site.BuildingA])), Grant(manager, "config.publish")], Ct);
        var registry = node.Services.GetRequiredService<IRegistryReader>();
        var server = registry.GetServer(registry.GetDevice(site.DoorA).Value.ServerId).Value;
        TypeRef door = new(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value);
        InventoryDevice Found(string id) => new(id, server.NativeId, null, door, id, new Dictionary<string, WpValue>(), new HashSet<CapabilityId>(), []);
        await node.StoreConnectionAsync(server.ConnectionId, Ct);
        (await node.Services.GetRequiredService<IInventoryReconciler>().ReconcileAsync(server.ConnectionId,
            new InventoryReport([], [Found("new-1"), Found("new-2")], IsComplete: false), new ReconcileOptions(false, site.BuildingB), Ct)).IsSuccess.ShouldBeTrue();
        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(TestApi.UserToken(manager, administrator: false));
        async Task<System.Net.HttpStatusCode> SendAsync(HttpMethod method, string path, object body, long? version = null)
        {
            using var request = new HttpRequestMessage(method, "/api/v1" + path) { Content = new StringContent(JsonSerializer.Serialize(body, ApiJson.Options), System.Text.Encoding.UTF8, "application/json") };
            if (version is { } v)
            {
                request.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"" + v + "\""));
            }

            using var response = await http.SendAsync(request, Ct);
            return response.StatusCode;
        }

        Task<System.Net.HttpStatusCode> PatchAsync(DeviceId device, LocationId at) =>
            SendAsync(HttpMethod.Patch, $"/devices/{device.Value}", new { locationId = at.Value, attributes = new { } }, registry.GetDevice(device).Value.Version);
        Task<System.Net.HttpStatusCode> BatchAsync(DeviceId device, LocationId at) =>
            SendAsync(HttpMethod.Post, "/registry/batch", new { changes = new[] { new { op = "patchDevice", id = device.Value, patch = new { locationId = at.Value, maintenance = true } } } });
        foreach (var write in new[] { PatchAsync, BatchAsync })
        {
            (await write(site.DoorB, site.BuildingB)).ShouldBe(System.Net.HttpStatusCode.Forbidden);
            (await write(site.DoorB, site.BuildingA)).ShouldBe(System.Net.HttpStatusCode.Forbidden);
            (await write(site.DoorA, site.BuildingB)).ShouldBe(System.Net.HttpStatusCode.Forbidden);
            registry.GetDevice(site.DoorA).Value.LocationId.ShouldBe(site.BuildingA);
            registry.GetDevice(site.DoorB).Value.LocationId.ShouldBe(site.BuildingB);
            (await write(site.DoorA, site.BuildingA)).ShouldBe(System.Net.HttpStatusCode.OK);
        }

        string[] first = ["new-1"], second = ["new-2"];
        var discovered = $"/connections/{server.ConnectionId.Value}/discovered";
        (await SendAsync(HttpMethod.Post, discovered + "/import", new { nativeIds = first, defaultLocation = site.BuildingB.Value })).ShouldBe(System.Net.HttpStatusCode.Forbidden);
        ((int)await SendAsync(HttpMethod.Post, discovered + "/import", new { nativeIds = first, defaultLocation = site.BuildingA.Value })).ShouldBeInRange(200, 204);
        registry.FindDeviceByNativeId(server.Id, "new-1").Value.LocationId.ShouldBe(site.BuildingA);
        ((int)await SendAsync(HttpMethod.Post, discovered + "/ignore", new { nativeIds = second })).ShouldBeInRange(200, 204);

        // The server is in building A; for somebody responsible for B the same item is out of reach.
        await Store(node).ReplaceAsync(manager, [Grant(manager, "config.registry.edit", new GrantScope(LocationsSubtree: [site.BuildingB]))], Ct);
        (await SendAsync(HttpMethod.Post, discovered + "/ignore", new { nativeIds = second, ignored = false })).ShouldBe(System.Net.HttpStatusCode.Forbidden);
    }

    [Fact]
    [Trait("spec", "CFG")]
    public async Task CFG_I_019_Nobody_changes_the_live_registry_over_HTTP_without_the_right_to_publish_a_second_person_and_a_record()
    {
        var users = new TestDirectory();
        var sink = new RecordingSink();
        await using var node = await StartAsync("i019", users, new() { ["Configuration:ApprovalRequiredFor:0"] = "registry.location" }, sink);
        var site = await SeedAsync(node);
        UserId editor = users.Add("editor"), publisher = users.Add("publisher");
        await Store(node).ReplaceAsync(editor, [Grant(editor, "config.registry.edit")], Ct);
        await Store(node).ReplaceAsync(publisher, [Grant(publisher, "config.registry.edit"), Grant(publisher, "config.publish")], Ct);
        var registry = node.Services.GetRequiredService<IRegistryReader>();
        async Task<(int Status, string Body)> SendAsync(UserId user, HttpMethod method, string path, object body)
        {
            using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(TestApi.UserToken(user, administrator: false));
            using var request = new HttpRequestMessage(method, "/api/v1" + path) { Content = new StringContent(JsonSerializer.Serialize(body, ApiJson.Options), System.Text.Encoding.UTF8, "application/json") };
            request.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"" + registry.GetDevice(site.DoorA).Value.Version + "\""));
            using var response = await http.SendAsync(request, Ct);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
        }

        Task<(int Status, string Body)> PatchAsync(UserId user, object patch) => SendAsync(user, HttpMethod.Patch, $"/devices/{site.DoorA.Value}", patch);
        Task<long> VersionsAsync() => node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct);
        object Door(bool maintenance) => new { op = "patchDevice", id = site.DoorA.Value, patch = new { maintenance } };
        object held = new { heldOpenAfter = WpValue.Duration(TimeSpan.FromMinutes(1)) };

        // A patch with attributes, as the configuration pages send it, is a publish like every other quick edit.
        (await PatchAsync(editor, new { attributes = held })).Status.ShouldBe(403);
        registry.GetDevice(site.DoorA).Value.Attributes.ShouldBeEmpty();
        var patched = await PatchAsync(publisher, new { attributes = held });
        patched.Status.ShouldBe(200, patched.Body);
        registry.GetDevice(site.DoorA).Value.Attributes["heldOpenAfter"].ShouldBe(WpValue.Duration(TimeSpan.FromMinutes(1)));
        (await VersionsAsync()).ShouldBe(1);
        var invalid = await PatchAsync(publisher, new { attributes = new { heldOpenAfter = WpValue.Duration(TimeSpan.FromHours(2)) } });
        invalid.Status.ShouldBe(400);
        invalid.Body.ShouldContain("/attributes/heldOpenAfter");
        (await PatchAsync(publisher, new { attributes = new { heldOpenAfter = (object?)null } })).Status.ShouldBe(200);
        registry.GetDevice(site.DoorA).Value.Attributes.ShouldBeEmpty();
        (await VersionsAsync()).ShouldBe(2);

        // A batch makes no version: it takes the right to publish, and nothing in it may need a second person.
        (await SendAsync(editor, HttpMethod.Post, "/registry/batch", new { changes = new[] { Door(true) } })).Status.ShouldBe(403);
        object location = new { op = "upsertLocation", location = new { id = Guid.CreateVersion7(), parentId = site.BuildingA.Value, name = new { @default = "Room" }, kind = "room", version = 0 } };
        var second = await SendAsync(publisher, HttpMethod.Post, "/registry/batch", new { changes = new[] { Door(true), location } });
        (second.Status, JsonDocument.Parse(second.Body).RootElement.GetProperty("code").GetString()).ShouldBe((403, "config.approval.required"));
        registry.GetDevice(site.DoorA).Value.Maintenance.ShouldBeFalse();
        sink.Records.ShouldNotContain(r => r.Action.Value == "config.changedDirectly");
        (await SendAsync(publisher, HttpMethod.Post, "/registry/batch", new { changes = new[] { Door(true) }, comment = "works" })).Status.ShouldBe(200);
        registry.GetDevice(site.DoorA).Value.Maintenance.ShouldBeTrue();
        (await VersionsAsync()).ShouldBe(2);
        var record = sink.Records.Single(r => r.Action.Value == "config.changedDirectly");
        (record.Actor.Id, record.Reason, record.Objects.Single().Type, record.Objects.Single().Id).ShouldBe((publisher.Value, "works", "registry.device", site.DoorA.Value));
        sink.Records.Count(r => r.Action.Value == "config.published").ShouldBe(2);

        // The import of a discovered device is asked for by a person too.
        var server = registry.GetServer(registry.GetDevice(site.DoorA).Value.ServerId).Value;
        TypeRef door = new(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value);
        await node.StoreConnectionAsync(server.ConnectionId, Ct);
        (await node.Services.GetRequiredService<IInventoryReconciler>().ReconcileAsync(server.ConnectionId, new InventoryReport([], [new InventoryDevice("new-1", server.NativeId, null, door, "new-1",
            new Dictionary<string, WpValue>(), new HashSet<CapabilityId>(), [])], IsComplete: false), new ReconcileOptions(false, site.BuildingA), Ct)).IsSuccess.ShouldBeTrue();
        string[] found = ["new-1"];
        Task<(int Status, string Body)> ImportAsync(UserId user) => SendAsync(user, HttpMethod.Post, $"/connections/{server.ConnectionId.Value}/discovered/import", new { nativeIds = found });
        (await ImportAsync(editor)).Status.ShouldBe(403);
        registry.FindDeviceByNativeId(server.Id, "new-1").IsSuccess.ShouldBeFalse();
        (await ImportAsync(publisher)).Status.ShouldBeInRange(200, 204);
        var imported = sink.Records.Where(r => r.Action.Value == "config.changedDirectly").ToList();
        imported.Count.ShouldBe(2, "the reconciliation of the node itself has no record");
        imported[1].Objects.Single().Id.ShouldBe(registry.FindDeviceByNativeId(server.Id, "new-1").Value.Id.Value);
    }

    [Fact]
    [Trait("spec", "CFG")]
    public async Task CFG_I_028_Discovered_devices_go_into_a_draft_only_where_the_user_may_edit_and_from_a_connection_they_may_see()
    {
        var users = new TestDirectory();
        await using var node = await StartAsync("i028", users);
        var site = await SeedAsync(node);
        UserId editor = users.Add("editor"), blind = users.Add("blind");
        GrantScope inB = new(LocationsSubtree: [site.BuildingB]);
        await Store(node).ReplaceAsync(editor, [Grant(editor, "config.registry.edit", inB), Grant(editor, "config.registry.view", inB), Grant(editor, "config.integrations.view")], Ct);
        await Store(node).ReplaceAsync(blind, [Grant(blind, "config.registry.edit")], Ct);
        var registry = node.Services.GetRequiredService<IRegistryReader>();
        var server = registry.GetServer(registry.GetDevice(site.DoorA).Value.ServerId).Value;
        string[] asked = ["new-1", "new-2", "invented"];
        TypeRef door = new(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value);
        await node.StoreConnectionAsync(server.ConnectionId, Ct);
        (await node.Services.GetRequiredService<IInventoryReconciler>().ReconcileAsync(server.ConnectionId, new InventoryReport([], [.. asked.Take(2).Select(n => new InventoryDevice(n, server.NativeId,
            null, door, n, new Dictionary<string, WpValue>(), new HashSet<CapabilityId>(), []))], IsComplete: false), new ReconcileOptions(false, site.BuildingA), Ct)).IsSuccess.ShouldBeTrue();

        async Task<JsonElement> SendAsync(UserId user, string path, object body, long? version = null)
        {
            using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(TestApi.UserToken(user, administrator: false));
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/drafts" + path) { Content = new StringContent(JsonSerializer.Serialize(body, ApiJson.Options), System.Text.Encoding.UTF8, "application/json") };
            if (version is { } expected)
            {
                request.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"" + expected + "\""));
            }

            using var response = await http.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.IsSuccessStatusCode.ShouldBeTrue(text);
            return JsonDocument.Parse(text).RootElement;
        }

        // new-1 goes to building B, new-2 to its server in building A.
        async Task<string> AddAsync(UserId user)
        {
            var draft = await SendAsync(user, string.Empty, new { name = "Import" });
            var added = await SendAsync(user, $"/{draft.GetProperty("id").GetGuid()}/discovered", new
            {
                connectionId = server.ConnectionId.Value,
                nativeIds = asked,
                overrides = new Dictionary<string, object> { ["new-1"] = new { locationId = site.BuildingB.Value, name = new { @default = "Side door" } } },
            }, draft.GetProperty("version").GetInt64());
            added.GetProperty("draft").GetProperty("entries").GetArrayLength().ShouldBe(added.GetProperty("added").GetInt32());
            return added.GetProperty("added").GetInt32() + " " + string.Join(" ", added.GetProperty("refused").EnumerateArray().Select(r => r.GetProperty("nativeId").GetString() + ":" + r.GetProperty("code").GetString()));
        }

        (await AddAsync(editor)).ShouldBe("1 new-2:common.forbidden invented:registry.discovered.not_found");
        (await AddAsync(blind)).ShouldBe("0 new-1:registry.discovered.not_found new-2:registry.discovered.not_found invented:registry.discovered.not_found");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("spec", "REG")]
    public async Task REG_I_021_A_patch_with_custom_fields_or_geometry_is_a_quick_edit(bool approval)
    {
        var users = new TestDirectory();
        var sink = new RecordingSink();
        await using var node = await StartAsync("i021" + approval, users, approval ? new() { ["Configuration:ApprovalRequiredFor:0"] = "registry.device" } : [], sink);
        var site = await SeedAsync(node);
        UserId editor = users.Add("editor"), publisher = users.Add("publisher");
        await Store(node).ReplaceAsync(editor, [Grant(editor, "config.registry.edit")], Ct);
        await Store(node).ReplaceAsync(publisher, [Grant(publisher, "config.registry.edit"), Grant(publisher, "config.publish")], Ct);
        var registry = node.Services.GetRequiredService<IRegistryReader>();
        var owner = new CustomFieldDefinition(CustomFieldId.New(), CustomFieldTarget.Device, "owner", LocalizedName.Of("Owner"), CustomFieldKind.String, false, [], 0);
        (await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertCustomField(owner)]), new Watchpoint.Registry.Contracts.ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
        async Task<(int Status, string? Code)> PatchAsync(UserId user, object patch)
        {
            using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(TestApi.UserToken(user, administrator: false));
            using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/devices/{site.DoorA.Value}") { Content = new StringContent(JsonSerializer.Serialize(patch, ApiJson.Options), System.Text.Encoding.UTF8, "application/json") };
            request.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"" + registry.GetDevice(site.DoorA).Value.Version + "\""));
            using var response = await http.SendAsync(request, Ct);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return ((int)response.StatusCode, body.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null);
        }

        foreach (var patch in new object[] { new { customFields = new { owner = WpValue.String("Security") } }, new { geometry = new { azimuth = 90 } } })
        {
            (await PatchAsync(editor, patch)).ShouldBe((403, "common.forbidden"));
            (await PatchAsync(publisher, patch)).ShouldBe((approval ? 202 : 200, null));
        }

        var device = registry.GetDevice(site.DoorA).Value;
        device.CustomFields.Count.ShouldBe(approval ? 0 : 1);
        device.Geometry.ShouldBe(approval ? null : new DeviceGeometry(Azimuth: 90));
        var records = sink.Records.Where(r => r.Action.Value == "config.published").ToList();
        sink.Records.ShouldNotContain(r => r.Action.Value == "config.changedDirectly");
        records.Select(r => (r.Actor.Id, r.Objects.Single().Id)).ShouldBe(Enumerable.Repeat(((Guid?)publisher.Value, (Guid?)site.DoorA.Value), approval ? 0 : 2));
    }

    private sealed class RecordingSink : Watchpoint.Audit.Contracts.IAuditSink
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Watchpoint.Audit.Contracts.AuditRecord> _records = [];

        public IReadOnlyCollection<Watchpoint.Audit.Contracts.AuditRecord> Records => _records;

        public ValueTask WriteAsync(Watchpoint.Audit.Contracts.AuditRecord record, CancellationToken ct = default)
        {
            _records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    private static IGrantStore Store(ConnectionNode node) => node.Services.GetRequiredService<IGrantStore>();

    private static IRightsCopyService Copy(ConnectionNode node) => node.Services.GetRequiredService<IRightsCopyService>();

    private static IUserGroupService Groups(ConnectionNode node) => node.Services.GetRequiredService<IUserGroupService>();

    private static RightGrant Grant(UserId user, string permission, GrantScope? scope = null) =>
        new(RightGrantId.New(), user, PermissionCode.FromTrusted(permission), scope ?? GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(),
            DateTimeOffset.UtcNow, user);

    [Fact]
    public async Task RGT_I_016_A_copy_or_its_undo_does_not_bring_back_what_another_node_took_away()
    {
        var users = new TestDirectory();
        await using var b = await StartAsync("i016", users, after: services =>
        {
            services.AddSingleton<IWorkOwnership, RightsIntegrationTests.Clustered>();
            services.Remove(services.Single(s => s.ImplementationType == typeof(RightsRefresher))); // the seconds before the next read
        });
        var (actor, source, target) = (users.Add("admin", admin: true), users.Add("guard A"), users.Add("guard B"));
        await Store(b).ReplaceAsync(source, [Grant(source, "operate.devices.view")], Ct);
        await Store(b).ReplaceAsync(target, [Grant(target, "alarms.view")], Ct);
        using var a = new GrantStore(new EfRightsPersistence(b.Services.GetRequiredService<IDbContextFactory<RightsDbContext>>()));
        async Task<List<string>> StoredAsync()
        {
            await a.LoadAsync(Ct);
            return [.. a.GetGrants(target).Select(g => g.Permission.Value).Order(StringComparer.Ordinal)];
        }

        async Task<Result<CopyOperation>> CopyAsync(CopyMode mode)
        {
            var request = new CopyRequest(source, [target], [], CopyWhat.Grants, mode, [], CopyExclusions.Default, null);
            return await Copy(b).ApplyAsync((await Copy(b).PreviewAsync(request, actor, Ct)).Value.PreviewId, actor, null, Ct);
        }

        await a.ReplaceAsync(target, [], Ct);
        Store(b).GetGrants(target).Count.ShouldBe(1, "B does not know it yet");
        (await CopyAsync(CopyMode.Merge)).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
        (await StoredAsync()).ShouldBeEmpty();
        (await CopyAsync(CopyMode.Merge)).IsSuccess.ShouldBeTrue("a new preview starts from what is stored");
        (await StoredAsync()).ShouldBe(["operate.devices.view"]);

        await Store(b).ReplaceAsync(target, [Grant(target, "alarms.view")], Ct);
        var replaced = (await CopyAsync(CopyMode.Replace)).Value;
        await a.ReplaceAsync(target, [], Ct);
        (await Copy(b).UndoAsync(replaced.Id, actor, Ct)).IsSuccess.ShouldBeFalse();
        (await StoredAsync()).ShouldBeEmpty();
    }

    private Task<ConnectionNode> StartAsync(string name, TestDirectory users, Dictionary<string, string?>? settings = null, Watchpoint.Audit.Contracts.IAuditSink? audit = null,
        Action<IServiceCollection>? after = null) =>
        ConnectionNode.StartAsync(postgres, "rgt-" + name, new NodeOptions(
            [new ConfigurationModule(), new RightsModule()],
            settings ?? [],
            services =>
            {
                if (audit is not null)
                {
                    services.AddSingleton(audit);
                }

                services.TryAddSingleton<IRightsUserLookup>(users);
                services.TryAddSingleton<ICopyDirectory>(users);
                services.TryAddSingleton<IUserBulkActions, NoBulkActions>();
            }, after), Ct);

    private static async Task<Site> SeedAsync(ConnectionNode node)
    {
        var a = LocationId.New();
        var b = LocationId.New();
        var server = ServerId.New();
        var doorA = DeviceId.New();
        var doorB = DeviceId.New();
        TypeRef door = new(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value);
        Device Door(DeviceId id, LocationId at, string native) => new(id, door, server, null, native, LocalizedName.Of(native), native, at, [], new Dictionary<string, WpValue>(),
            new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 0);
        var result = await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch(
        [
            new RegistryChange.UpsertLocation(new Location(a, node.Root, LocalizedName.Of("A"), LocationKind.Building, "", 0, null, null, null, 0, 0)),
            new RegistryChange.UpsertLocation(new Location(b, node.Root, LocalizedName.Of("B"), LocationKind.Building, "", 0, null, null, null, 1, 0)),
            new RegistryChange.UpsertServer(new Server(server, new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value), ConnectionId.New(),
                null, "srv-1", null, "Server", a, [], new Dictionary<string, WpValue>(), true, false, 0)),
            new RegistryChange.UpsertDevice(Door(doorA, a, "door-a")),
            new RegistryChange.UpsertDevice(Door(doorB, b, "door-b")),
        ]), new RegistryChangeContext(null, "test"), Ct);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        return new Site(a, b, doorA, doorB);
    }

    private sealed record Site(LocationId BuildingA, LocationId BuildingB, DeviceId DoorA, DeviceId DoorB);

    /// <summary>The users as IDN would give them, to the evaluator and to the rights copy.</summary>
    internal sealed class TestDirectory : IRightsUserLookup, ICopyDirectory
    {
        private readonly Dictionary<UserId, CopyUser> _users = [];

        public event EventHandler<UserId>? UserChanged
        {
            add { }
            remove { }
        }

        public UserId Add(string name, UserKind kind = UserKind.Person, bool admin = false)
        {
            var id = UserId.New();
            _users[id] = new CopyUser(id, name, kind, true, admin, new HashSet<ClientKind> { ClientKind.Desktop }, [], SessionPolicy.Default, "en", MfaPolicy.Inherit, 1);
            return id;
        }

        public RightsUser? Find(UserId id) => _users.TryGetValue(id, out var u) ? new RightsUser(u.Kind, u.Enabled, u.Administrator, null, null) : null;

        CopyUser? ICopyDirectory.Find(UserId id) => _users.GetValueOrDefault(id);

        public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, UserId actor, CancellationToken ct) => Task.FromResult(Result.Success());
    }

    internal sealed class NoBulkActions : IUserBulkActions
    {
        public Task<Result> RunAsync(UserId user, GroupBulkAction action, DateTimeOffset? parameter, UserId actor, CancellationToken ct) => Task.FromResult(Result.Success());
    }
}
