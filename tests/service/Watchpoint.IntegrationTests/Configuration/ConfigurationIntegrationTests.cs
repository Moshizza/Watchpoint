using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Alarms.Internal.Procedures;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scheduling;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

/// <summary>
/// Publish end to end (spec CFG §13, CFG-I-001…006, 008; T3.02): a node with the registry and the configuration modules
/// on PostgreSQL and NATS; the registry applies, with the integration runtime (T3.02b) and the alarms (T3.02c) where a test needs them.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "CFG")]
public sealed class ConfigurationIntegrationTests(PostgresContainerFixture postgres)
{
    private static readonly UserId _alice = UserId.From(Guid.Parse("0a000000-0000-0000-0000-00000000a11c"));
    private static readonly UserId _bob = UserId.From(Guid.Parse("0b000000-0000-0000-0000-000000000b0b"));
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CFG_I_036_A_lock_released_while_it_is_renewed_is_gone_and_a_release_of_an_older_id_removes_nothing()
    {
        await using var node = await StartAsync("i036");
        var locks = node.Services.GetRequiredService<ISoftLockStore>();
        var now = new DateTimeOffset(2026, 1, 5, 8, 30, 0, TimeSpan.Zero);
        SoftLock New() => new(Guid.CreateVersion7(), new ConfigObjectRef("registry.device", Guid.CreateVersion7()), _alice, now, now.AddMinutes(30));

        // The renewal comes first, the release while it is on its way.
        var held = New();
        (await locks.TrySetAsync(held, null, Ct)).ShouldBeTrue();
        var renewed = await InTurnAsync(node, held, () => locks.TrySetAsync(held with { ExpiresAt = now.AddHours(1) }, held.Id, Ct), () => locks.RemoveAsync(held.Id, Ct));
        renewed.ShouldBe((true, true));
        (await locks.GetAsync(held.Ref, Ct)).ShouldBeNull();

        // The same with the holder taking it again: that lock has another id and stays.
        var first = New();
        var second = first with { Id = Guid.CreateVersion7(), ExpiresAt = now.AddHours(1) };
        (await locks.TrySetAsync(first, null, Ct)).ShouldBeTrue();
        var taken = await InTurnAsync(node, first, () => locks.TrySetAsync(second, first.Id, Ct), () => locks.RemoveAsync(first.Id, Ct));
        taken.ShouldBe((true, false));
        (await locks.GetAsync(first.Ref, Ct)).ShouldBe(second);
        (await locks.FindAsync(first.Id, Ct)).ShouldBeNull();
    }

    /// <summary>Runs two changes of a lock that both wait for its row, the first one first.</summary>
    private static async Task<(bool First, bool Second)> InTurnAsync(ConnectionNode node, SoftLock held, Func<Task<bool>> first, Func<Task<bool>> second)
    {
        await using var gate = new NpgsqlConnection(node.Database.ConnectionString);
        await gate.OpenAsync(Ct);
        await using var transaction = await gate.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand("SELECT id FROM wp_config.locks WHERE id = $1 FOR UPDATE", gate, transaction) { Parameters = { new() { Value = held.Id } } })
        {
            (await hold.ExecuteScalarAsync(Ct)).ShouldBe(held.Id);
        }

        async Task WaitForAsync(long waiting) =>
            await Eventually.UntilAsync(
                async () => await node.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", Ct) == waiting,
                _wait, $"{waiting} changes wait for the row", ct: Ct);

        var one = first();
        await WaitForAsync(1);
        var two = second();
        await WaitForAsync(2);
        await transaction.CommitAsync(Ct);
        return (await one, await two);
    }

    [Fact]
    public async Task CFG_I_001_Publish_across_registry_types_in_one_transaction_with_real_PostgreSQL()
    {
        await using var node = await StartAsync("i001");
        var (_, door) = await SeedAsync(node);
        var revision = node.Registry.Revision;
        var lobby = Guid.CreateVersion7();
        var family = Guid.CreateVersion7();
        var tag = Guid.CreateVersion7();
        var drafts = Drafts(node);

        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.location", lobby, EntryOperation.Create, $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");
        draft = await SetAsync(node, draft, "registry.tagFamily", family, EntryOperation.Create, """{"key":"zone","name":{"default":"Zone"},"exclusive":true}""");
        draft = await SetAsync(node, draft, "registry.tag", tag, EntryOperation.Create, $$"""{"key":"public","name":{"default":"Public"},"familyId":"{{family}}"}""");
        var live = RegistryDocuments.Load(node.Registry, "registry.device", door.Value)!;
        var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
        edited["name"] = JsonSerializer.SerializeToElement(new { @default = "Main door" });
        edited["locationId"] = JsonSerializer.SerializeToElement(lobby.ToString("D"));
        edited["tags"] = JsonSerializer.SerializeToElement(new[] { tag.ToString("D") });
        draft = await SetAsync(node, draft, "registry.device", door.Value, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty(string.Join("; ", draft.Problems.Select(p => p.Code + " " + p.Path)));

        var outcome = await PublishAsync(node, draft);

        outcome.ShouldBe(new PublishOutcome(DraftStatus.Published, 1));
        var device = node.Registry.GetDevice(door).Value;
        device.DisplayName!.Default.ShouldBe("Main door");
        device.LocationId.Value.ShouldBe(lobby);
        device.Tags.ShouldBe([TagId.From(tag)]);
        node.Registry.GetLocation(LocationId.From(lobby)).Value.ParentId.ShouldBe(node.Root);
        node.Registry.Revision.ShouldBe(revision + 1, "one registry batch for the whole change set");
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(1);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.version_entries WHERE version = 1", Ct)).ShouldBe(4);
        (await node.ScalarAsync<string>("SELECT status FROM wp_config.drafts WHERE id = @id", Ct, ("id", draft.Id.Value))).ShouldBe("Published");
        var detail = (await Versions(node).GetAsync(1, Ct)).Value;
        detail.Diff.Single(d => d.Ref.Type == "registry.device").Changes.Select(c => c.Path).ShouldContain("/locationId");

        // config.published on WP_CFG.
        // Appended before the publish returns.
        var published = (await ReadCfgAsync(node)).Single(r => r.Envelope.Kind == "config.published");
        published.Envelope.Body.GetProperty("version").GetInt64().ShouldBe(1);
        published.Envelope.Body.GetProperty("changes").GetArrayLength().ShouldBe(4);
        _ = drafts;
    }

    [Fact]
    public async Task CFG_I_001_Device_attributes_and_location_address_publish_through_their_documents()
    {
        await using var node = await StartAsync("i001attrs");
        var (_, door) = await SeedAsync(node);
        var lobby = Guid.CreateVersion7();

        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.location", lobby, EntryOperation.Create,
            $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}","address":"1 Main Street"}""");
        var live = RegistryDocuments.Load(node.Registry, "registry.device", door.Value)!;
        var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
        edited["attributes"] = JsonSerializer.Deserialize<JsonElement>("""{"fps":{"k":"int","v":25}}""");
        draft = await SetAsync(node, draft, "registry.device", door.Value, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty(string.Join("; ", draft.Problems.Select(p => p.Code + " " + p.Path)));

        (await PublishAsync(node, draft)).ShouldBe(new PublishOutcome(DraftStatus.Published, 1));
        node.Registry.GetDevice(door).Value.Attributes["fps"].ShouldBe(WpValue.Int(25));
        node.Registry.GetLocation(LocationId.From(lobby)).Value.Address.ShouldBe("1 Main Street");
        var location = RegistryDocuments.Load(node.Registry, "registry.location", lobby)!;
        location.Content.GetProperty("address").GetString().ShouldBe("1 Main Street");
        live = RegistryDocuments.Load(node.Registry, "registry.device", door.Value)!;
        live.Content.GetProperty("attributes").GetProperty("fps").GetProperty("v").GetInt64().ShouldBe(25);

        // An attribute the document no longer has is removed.
        edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
        edited["attributes"] = JsonSerializer.Deserialize<JsonElement>("{}");
        draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.device", door.Value, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);
        (await PublishAsync(node, draft)).ShouldBe(new PublishOutcome(DraftStatus.Published, 2));
        node.Registry.GetDevice(door).Value.Attributes.ShouldNotContainKey("fps");
    }

    [Fact]
    public async Task CFG_I_024_Custom_fields_and_geometry_publish_roll_back_and_go_with_their_definition()
    {
        await using var node = await StartAsync("i020");
        var (_, door) = await SeedAsync(node);
        Guid state = Guid.CreateVersion7(), owner = Guid.CreateVersion7();
        JsonElement DeviceNow() => RegistryDocuments.Load(node.Registry, "registry.device", door.Value)!.Content;
        string FieldsNow() => DeviceNow().GetProperty("customFields").GetRawText();
        async Task<Draft> EditDoorAsync(Draft draft, string customFields, string geometry)
        {
            var live = RegistryDocuments.Load(node.Registry, "registry.device", door.Value)!;
            var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
            edited["customFields"] = JsonSerializer.Deserialize<JsonElement>(customFields);
            edited["geometry"] = JsonSerializer.Deserialize<JsonElement>(geometry);
            return await SetAsync(node, draft, "registry.device", door.Value, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);
        }

        // Fields and their values in one publish, the device first in the draft.
        FieldsNow().ShouldBe("{}");
        var draft = await EditDoorAsync(await NewDraftAsync(node), "{}", """{"latitude":48.85,"longitude":2.35,"azimuth":90}""");
        draft = await SetAsync(node, draft, "registry.customField", state, EntryOperation.Create,
            """{"key":"state","name":{"default":"State"},"target":"device","valueType":"enum","options":["good","bad"]}""");
        draft = await SetAsync(node, draft, "registry.customField", owner, EntryOperation.Create, """{"key":"owner","name":{"default":"Owner"},"target":"device","valueType":"string","required":true}""");
        draft = await EditDoorAsync(draft, """{"state":{"k":"str","v":"good"},"owner":{"k":"str","v":"Security"}}""", """{"latitude":48.85,"longitude":2.35,"azimuth":90}""");
        (await PublishAsync(node, draft)).Version.ShouldBe(1);
        node.Registry.GetDevice(door).Value.CustomFields[CustomFieldId.From(state)].ShouldBe(WpValue.String("good"));
        node.Registry.GetDevice(door).Value.Geometry.ShouldBe(new DeviceGeometry(48.85, 2.35, 90));

        // Another key and other options, and the device with them; a value left out goes.
        var field = RegistryDocuments.Load(node.Registry, "registry.customField", state)!;
        draft = await SetAsync(node, await NewDraftAsync(node), "registry.customField", state, EntryOperation.Update,
            """{"key":"condition","name":{"default":"Condition"},"target":"device","valueType":"enum","options":["worn"]}""", field.Version);
        draft = await EditDoorAsync(draft, """{"condition":{"k":"str","v":"worn"},"owner":{"k":"str","v":"Security"}}""", "{}");
        (await PublishAsync(node, draft)).Version.ShouldBe(2);
        FieldsNow().ShouldBe("""{"condition":{"k":"str","v":"worn"},"owner":{"k":"str","v":"Security"}}""");
        node.Registry.GetDevice(door).Value.Geometry.ShouldBeNull();

        // Back to version 1: key, options, values and position.
        var rollbackId = (await Versions(node).CreateRollbackDraftAsync(2, _bob, restore: false, Ct)).Value;
        (await PublishAsync(node, (await Drafts(node).GetAsync(rollbackId, _bob, Ct)).Value, _bob)).Version.ShouldBe(3);
        FieldsNow().ShouldBe("""{"owner":{"k":"str","v":"Security"},"state":{"k":"str","v":"good"}}""");
        DeviceNow().GetProperty("geometry").GetRawText().ShouldBe("""{"latitude":48.85,"longitude":2.35,"azimuth":90}""");

        // A direct patch is a version too: what it leaves out stays.
        var router = node.Services.GetRequiredService<IRegistryQuickEditRouter>();
        var patched = await router.PatchDeviceAsync(door, new DevicePatch(
            CustomFieldsMerge: new Dictionary<string, WpValue> { ["state"] = WpValue.String("bad") },
            GeometryMerge: new Optional<DeviceGeometryPatch?>(new DeviceGeometryPatch(Azimuth: 180))), null, _alice, Ct);
        patched.ShouldBe(new RegistryQuickEditResult(true));
        FieldsNow().ShouldBe("""{"owner":{"k":"str","v":"Security"},"state":{"k":"str","v":"bad"}}""");
        node.Registry.GetDevice(door).Value.Geometry.ShouldBe(new DeviceGeometry(48.85, 2.35, 180));
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(4);

        // Deleting the field: announced, and its value gone; a rollback brings the field back, not the value.
        field = RegistryDocuments.Load(node.Registry, "registry.customField", state)!;
        var deletion = (await Drafts(node).SetEntryAsync((draft = await NewDraftAsync(node)).Id, _alice, draft.Version, new EntryRequest(field.Ref, EntryOperation.Delete, field.Version, null), Ct)).Value;
        deletion.Problems.Select(p => (p.Severity, p.Code)).ShouldBe([(ProblemSeverity.Warning, "registry.custom_field.values_deleted")]);
        (await PublishAsync(node, deletion.Draft)).Version.ShouldBe(5);
        FieldsNow().ShouldBe("""{"owner":{"k":"str","v":"Security"}}""");
        rollbackId = (await Versions(node).CreateRollbackDraftAsync(5, _bob, restore: false, Ct)).Value;
        (await PublishAsync(node, (await Drafts(node).GetAsync(rollbackId, _bob, Ct)).Value, _bob)).Version.ShouldBe(6);
        node.Registry.GetCustomFields(CustomFieldTarget.Device).Single(f => f.Key == "state").Options.ShouldBe(["good", "bad"]);
        FieldsNow().ShouldBe("""{"owner":{"k":"str","v":"Security"}}""");
    }

    [Fact]
    [Trait("spec", "LIC")]
    public async Task LIC_I_017_Licensing_reads_when_the_configuration_was_first_published()
    {
        await using var node = await StartAsync("lic017");
        var first = new FirstVersion(() => node.Services.GetService<IVersionService>());
        (await first.PublishedAtAsync(Ct)).ShouldBeNull();

        for (var version = 1; version <= 2; version++)
        {
            var draft = await SetAsync(node, await NewDraftAsync(node), "registry.location", Guid.CreateVersion7(), EntryOperation.Create,
                $$"""{"name":{"default":"Zone {{version}}"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");
            (await PublishAsync(node, draft)).Version.ShouldBe(version);
        }

        var stored = await node.ScalarAsync<DateTime>("SELECT published_at FROM wp_config.versions WHERE version = 1", Ct);
        (await first.PublishedAtAsync(Ct)).ShouldBe(new DateTimeOffset(stored, TimeSpan.Zero));
    }

    [Fact]
    public async Task CFG_I_032_Coordinates_of_the_site_and_of_a_location_publish_stay_and_roll_back()
    {
        await using var node = await StartAsync("i032");
        await SeedAsync(node);
        var site = node.Registry.Site.Id.Value;
        ConfigDocument Live(string type, Guid id) => RegistryDocuments.Load(node.Registry, type, id)!;
        string PointOf(string type, Guid id) => Live(type, id).Content.GetProperty("coordinates").GetRawText();
        Task<Draft> EditAsync(Draft draft, string type, Guid id, string content) => SetAsync(node, draft, type, id, EntryOperation.Update, content, Live(type, id).Version);

        PointOf("registry.site", site).ShouldBe("{}");
        var draft = await EditAsync(await NewDraftAsync(node), "registry.site", site,
            """{"name":{"default":"HQ"},"timeZone":"Europe/Paris","address":"1 Main Street","coordinates":{"latitude":48.85,"longitude":2.35}}""");
        draft = await EditAsync(draft, "registry.location", node.Root.Value, """{"name":{"default":"Campus"},"kind":"site","coordinates":{"latitude":48.86,"longitude":2.36}}""");
        (await PublishAsync(node, draft)).Version.ShouldBe(1);
        node.Registry.Site.ShouldSatisfyAllConditions(s => s.DefaultTimezone.ShouldBe("Europe/Paris"), s => s.Address.ShouldBe("1 Main Street"),
            s => s.Coordinates.ShouldBe(new GeoPoint(48.85, 2.35, null)));
        PointOf("registry.location", node.Root.Value).ShouldBe("""{"latitude":48.86,"longitude":2.36}""");
        (await node.ScalarAsync<double>("SELECT geo_lon FROM wp_registry.locations WHERE geo_lon IS NOT NULL", Ct)).ShouldBe(2.36);

        // A document that does not know them leaves them; an empty member takes them away.
        draft = await EditAsync(await NewDraftAsync(node), "registry.site", site, """{"name":{"default":"HQ 2"}}""");
        draft = await EditAsync(draft, "registry.location", node.Root.Value, """{"name":{"default":"Campus"},"kind":"site","coordinates":{}}""");
        (await PublishAsync(node, draft)).Version.ShouldBe(2);
        PointOf("registry.site", site).ShouldBe("""{"latitude":48.85,"longitude":2.35}""");
        node.Registry.GetLocation(node.Root).Value.Coordinates.ShouldBeNull();

        var rollbackId = (await Versions(node).CreateRollbackDraftAsync(2, _bob, restore: false, Ct)).Value;
        (await PublishAsync(node, (await Drafts(node).GetAsync(rollbackId, _bob, Ct)).Value, _bob)).Version.ShouldBe(3);
        PointOf("registry.location", node.Root.Value).ShouldBe("""{"latitude":48.86,"longitude":2.36}""");
        node.Registry.Site.Address.ShouldBe("1 Main Street");
    }

    [Fact]
    public async Task CFG_I_041_The_look_of_the_site_publishes_stays_and_rolls_back()
    {
        await using var node = await StartAsync("i041");
        await SeedAsync(node);
        var site = node.Registry.Site.Id.Value;
        string Look() => RegistryDocuments.Load(node.Registry, "registry.site", site)!.Content.GetProperty("appearance").GetRawText();
        async Task<Draft> EditAsync(string content) =>
            await SetAsync(node, await NewDraftAsync(node), "registry.site", site, EntryOperation.Update, content, node.Registry.Site.Version);

        Look().ShouldBe("{}");
        (await PublishAsync(node, await EditAsync("""{"name":{"default":"HQ"},"appearance":{"skin":"ocean"}}"""))).Version.ShouldBe(1);
        Look().ShouldBe("""{"skin":"ocean","colours":{}}""");
        (await node.ScalarAsync<string>("SELECT appearance->>'skin' FROM wp_registry.sites", Ct)).ShouldBe("ocean");

        // A document that does not know it leaves it; an empty one is the standard look.
        (await PublishAsync(node, await EditAsync("""{"name":{"default":"HQ 2"}}"""))).Version.ShouldBe(2);
        Look().ShouldBe("""{"skin":"ocean","colours":{}}""");
        (await PublishAsync(node, await EditAsync("""{"name":{"default":"HQ 2"},"appearance":{}}"""))).Version.ShouldBe(3);
        Look().ShouldBe("{}");

        var rollbackId = (await Versions(node).CreateRollbackDraftAsync(3, _bob, restore: false, Ct)).Value;
        (await PublishAsync(node, (await Drafts(node).GetAsync(rollbackId, _bob, Ct)).Value, _bob)).Version.ShouldBe(4);
        Look().ShouldBe("""{"skin":"ocean","colours":{}}""");

        // Its own colours lie on top; what nobody could read is not published, and with the last one gone the skin is as it was.
        const string Own = """{"skin":"ocean","colours":{"dark":{"state-normal":"#4488ff"}}}""";
        (await PublishAsync(node, await EditAsync($$"""{"name":{"default":"HQ 2"},"appearance":{{Own}}}"""))).Version.ShouldBe(5);
        Look().ShouldBe(Own);
        (await EditAsync("""{"name":{"default":"HQ 2"},"appearance":{"skin":"ocean","colours":{"dark":{"state-alarm":"#802020","side":"red","bar":7}}}}""")).Problems
            .Where(p => p.Severity == ProblemSeverity.Error).Select(p => $"{p.Path} {p.Code}").ShouldBe(
            [
                "/appearance/colours/dark/side common.value.invalid_format",
                "/appearance/colours/dark/bar common.value.invalid_format",
                "/appearance/colours/dark/state-alarm registry.site.colour_unreadable",
            ], ignoreOrder: true);

        // A client that does not know the colours leaves them, also with another skin; a version from before them takes them away.
        (await PublishAsync(node, await EditAsync("""{"name":{"default":"HQ 3"},"appearance":{"skin":"dawn"}}"""))).Version.ShouldBe(6);
        Look().ShouldBe("""{"skin":"dawn","colours":{"dark":{"state-normal":"#4488ff"}}}""");
        (await node.ScalarAsync<string>("SELECT appearance::text || colours::text FROM wp_registry.sites", Ct)).ShouldBe("""{"skin": "dawn"}{"dark": {"state-normal": "#4488ff"}}""");
        var before = (await Versions(node).CreateRollbackDraftAsync(4, _bob, restore: true, Ct)).Value;
        (await PublishAsync(node, (await Drafts(node).GetAsync(before, _bob, Ct)).Value, _bob)).Version.ShouldBe(7);
        Look().ShouldBe("""{"skin":"ocean","colours":{}}""");
    }

    [Fact]
    public async Task CFG_I_001_Publish_across_registry_and_integration_types_in_one_transaction()
    {
        await using var node = await StartAsync("i001irt");
        var connection = (await node.Connections.CreateAsync(Simulator(node), new ChangeContext(null, "test"), Ct)).Value;
        var lobby = Guid.CreateVersion7();
        var live = (await node.Services.GetRequiredService<IntegrationsConfigSource>().LoadAsync(IntegrationsDocuments.ConnectionType, connection.Value, Ct))!;
        var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
        edited["name"] = JsonSerializer.SerializeToElement(new { @default = "Renamed simulator" });
        edited["enabled"] = JsonSerializer.SerializeToElement(false);

        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.location", lobby, EntryOperation.Create, $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");
        draft = await SetAsync(node, draft, IntegrationsDocuments.ConnectionType, connection.Value, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty(string.Join("; ", draft.Problems.Select(p => p.Code + " " + p.Path)));

        (await PublishAsync(node, draft)).ShouldBe(new PublishOutcome(DraftStatus.Published, 1));

        var stored = node.Connections.Get(connection).Value;
        stored.Name.Default.ShouldBe("Renamed simulator");
        stored.Enabled.ShouldBeFalse();
        stored.Version.ShouldBe(live.Version + 1);
        (await node.ScalarAsync<string>("SELECT enabled::text FROM wp_integrations.connections WHERE id = @id", Ct, ("id", connection.Value))).ShouldBe("false");
        node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess.ShouldBeTrue();
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.version_entries WHERE version = 1", Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task CFG_I_001_A_refusal_of_the_connection_rolls_back_the_registry_change()
    {
        await using var node = await StartAsync("i001rb");
        var connection = (await node.Connections.CreateAsync(Simulator(node), new ChangeContext(null, "test"), Ct)).Value;
        var lobby = Guid.CreateVersion7();
        var live = (await node.Services.GetRequiredService<IntegrationsConfigSource>().LoadAsync(IntegrationsDocuments.ConnectionType, connection.Value, Ct))!;
        var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
        edited["describeInterval"] = JsonSerializer.SerializeToElement("PT1S"); // below the minute the runtime accepts
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.location", lobby, EntryOperation.Create, $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");
        draft = await SetAsync(node, draft, IntegrationsDocuments.ConnectionType, connection.Value, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);

        var result = await node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, draft.Owner, draft.Version, null, null, Ct);

        result.IsSuccess.ShouldBeFalse();
        node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess.ShouldBeFalse();
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(0);
        node.Connections.Get(connection).Value.Version.ShouldBe(live.Version);
    }

    [Fact]
    public async Task CFG_I_001_Publish_across_registry_alarm_and_integration_types_in_one_transaction()
    {
        await using var node = await StartAsync("i001alm", alarms: true);
        var connection = (await node.Connections.CreateAsync(Simulator(node), new ChangeContext(null, "test"), Ct)).Value;
        var lobby = Guid.CreateVersion7();
        var procedure = Guid.CreateVersion7();
        var rule = ForcedRule("it.cfg.forced") with { Procedure = ProcedureId.From(procedure) };
        var live = (await node.Services.GetRequiredService<IntegrationsConfigSource>().LoadAsync(IntegrationsDocuments.ConnectionType, connection.Value, Ct))!;
        var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
        edited["name"] = JsonSerializer.SerializeToElement(new { @default = "Renamed simulator" });
        var settings = (await Type(node, AlarmDocuments.SettingsType).LoadAsync(AlarmDocuments.SettingsId, Ct))!;

        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.location", lobby, EntryOperation.Create, $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");
        draft = await SetAsync(node, draft, IntegrationsDocuments.ConnectionType, connection.Value, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);
        draft = await SetAsync(node, draft, AlarmDocuments.ProcedureType, procedure, EntryOperation.Create,
            """{"name":{"default":"Forced door"},"steps":[{"id":"read","kind":"instruction","label":{"default":"Check the door"},"mandatory":true}]}""");
        draft = await SetAsync(node, draft, AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, AlarmDocuments.Of(rule).Content.GetRawText());
        draft = await SetAsync(node, draft, AlarmDocuments.SettingsType, AlarmDocuments.SettingsId, EntryOperation.Update,
            """{"priorityBands":[{"name":"urgent","min":1,"max":499},{"name":"normal","min":500,"max":1000}]}""", settings.Version);
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty(string.Join("; ", draft.Problems.Select(p => p.Code + " " + p.Path)));

        (await PublishAsync(node, draft)).ShouldBe(new PublishOutcome(DraftStatus.Published, 1));

        var stored = node.Services.GetRequiredService<AlarmRuleService>().Get(rule.Id).Value;
        stored.Version.ShouldBe(1);
        stored.Procedure.ShouldBe(ProcedureId.From(procedure));
        node.Services.GetRequiredService<Watchpoint.Alarms.RuleSet>().Index.Rules.Select(r => r.Rule.Id).ShouldContain(rule.Id, "the rule compiles: its procedure was applied first");
        node.Services.GetRequiredService<ProcedureService>().Current(ProcedureId.From(procedure))!.Version.ShouldBe(1);
        node.Services.GetRequiredService<PriorityBands>().BandOf(300).ShouldBe("urgent");
        node.Connections.Get(connection).Value.Name.Default.ShouldBe("Renamed simulator");
        node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess.ShouldBeTrue();
        (await node.ScalarAsync<long>("SELECT version FROM wp_alarms.rules WHERE id = @id", Ct, ("id", rule.Id.Value))).ShouldBe(1);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_alarms.procedures WHERE id = @id", Ct, ("id", procedure))).ShouldBe(1);
        (await node.ScalarAsync<string>("SELECT document::text FROM wp_alarms.settings WHERE key = 'priorityBands.version'", Ct)).ShouldBe("1");
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.version_entries WHERE version = 1", Ct)).ShouldBe(5);
    }

    [Fact]
    public async Task CFG_I_040_A_draft_deletes_a_connection_only_with_its_servers_and_devices()
    {
        await using var node = await StartAsync("i040", alarms: true);
        var id = (await node.Connections.CreateAsync(Simulator(node) with { AutoImport = true, StartNow = true }, new ChangeContext(null, "test"), Ct)).Value;
        await Eventually.UntilAsync(() => node.Connections.GetStatus(id) is { State: ConnectionState.Connected, Inventory: null } && node.Registry.GetServersOfConnection(id).Count > 0, _wait,
            "devices imported", ct: Ct);
        var servers = node.Registry.GetServersOfConnection(id).Select(s => s.Id).ToList();
        var devices = node.Registry.QueryDevices(new DeviceQuery(Servers: servers), new PageRequest(PageRequest.MaxLimit)).Items;
        devices.ShouldNotBeEmpty();
        (await node.ScalarAsync<string>("INSERT INTO wp_registry.discovered_items (connection_id, native_id, kind, server_native_id, type_id, type_version, vendor_name, vendor_attributes, status, first_seen, last_seen)"
            + " VALUES (@id, 'new', 'device', 'srv', 'ac.door', '1.0.0', 'New door', '{}', 'new', now(), now()) RETURNING native_id", Ct, ("id", id.Value))).ShouldBe("new");

        // The rule names one of the devices: the page of the connection says so before.
        var rule = ForcedRule("it.cfg.uses") with { Scope = new RuleScope { Devices = [devices.First(d => d.Type.Id.Value == "ac.door").Id] } };
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, AlarmDocuments.Of(rule).Content.GetRawText());
        await PublishAsync(node, draft);
        var uses = await node.Services.GetRequiredService<IConnectionUses>().FindAsync(servers, [.. devices.Select(d => d.Id)], _alice, Ct);
        uses.Count.ShouldBe(1);
        uses.Shown.ShouldHaveSingleItem().ShouldBe(new ConnectionUse(AlarmDocuments.RuleType, rule.Id.Value, "it.cfg.uses"));

        // The connection alone: the draft says how many devices it has, and is not published.
        var version = node.Connections.Get(id).Value.Version;
        draft = await DeleteAsync(await NewDraftAsync(node), IntegrationsDocuments.ConnectionType, id.Value, version);
        var problem = draft.Problems.Single(p => p.Code == IntegrationErrors.ConnectionNotEmpty);
        problem.Severity.ShouldBe(ProblemSeverity.Error);
        problem.Args["servers"].ShouldBe(servers.Count);
        problem.Args["devices"].ShouldBe(devices.Count);
        (await node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, draft.Owner, draft.Version, null, null, Ct)).IsSuccess.ShouldBeFalse();
        node.Connections.Get(id).IsSuccess.ShouldBeTrue();

        // With them, and without the rule: one version takes it all away.
        draft = await DeleteAsync(draft, AlarmDocuments.RuleType, rule.Id.Value, 1);
        foreach (var link in devices.SelectMany(d => node.Registry.GetLinks(d.Id)).DistinctBy(l => l.Id))
        {
            draft = await DeleteAsync(draft, "registry.link", link.Id.Value, link.Version);
        }

        foreach (var device in devices)
        {
            draft = await DeleteAsync(draft, "registry.device", device.Id.Value, node.Registry.GetDevice(device.Id).Value.Version);
        }

        foreach (var server in servers)
        {
            draft = await DeleteAsync(draft, "registry.server", server.Value, node.Registry.GetServer(server).Value.Version);
        }

        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty(string.Join("; ", draft.Problems.Select(p => p.Code + " " + p.Object)));
        await PublishAsync(node, draft);
        node.Connections.Get(id).IsSuccess.ShouldBeFalse();
        (await node.ScalarAsync<long>("SELECT (SELECT count(*) FROM wp_registry.devices) + (SELECT count(*) FROM wp_registry.servers) + (SELECT count(*) FROM wp_registry.discovered_items)"
            + " + (SELECT count(*) FROM wp_integrations.connections)", Ct)).ShouldBe(0);

        async Task<Draft> DeleteAsync(Draft into, string type, Guid of, long version)
        {
            var set = await Drafts(node).SetEntryAsync(into.Id, into.Owner, into.Version, new EntryRequest(new ConfigObjectRef(type, of), EntryOperation.Delete, version, null), Ct);
            set.IsSuccess.ShouldBeTrue(set.IsSuccess ? null : set.Error.Code.Value);
            return set.Value.Draft;
        }
    }

    [Fact]
    public async Task CFG_I_001_A_refusal_of_the_connection_rolls_back_the_alarm_rule()
    {
        await using var node = await StartAsync("i001almrb", alarms: true);
        var connection = (await node.Connections.CreateAsync(Simulator(node), new ChangeContext(null, "test"), Ct)).Value;
        var rule = ForcedRule("it.cfg.rolledback");
        var live = (await node.Services.GetRequiredService<IntegrationsConfigSource>().LoadAsync(IntegrationsDocuments.ConnectionType, connection.Value, Ct))!;
        var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
        edited["describeInterval"] = JsonSerializer.SerializeToElement("PT1S"); // below the minute the runtime accepts
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, AlarmDocuments.Of(rule).Content.GetRawText());
        draft = await SetAsync(node, draft, IntegrationsDocuments.ConnectionType, connection.Value, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);

        var result = await node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, draft.Owner, draft.Version, null, null, Ct);

        result.IsSuccess.ShouldBeFalse();
        var rules = node.Services.GetRequiredService<AlarmRuleService>();
        rules.Get(rule.Id).IsSuccess.ShouldBeFalse();
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_alarms.rules WHERE id = @id", Ct, ("id", rule.Id.Value))).ShouldBe(0);
        (await rules.SaveAsync(ForcedRule("it.cfg.direct"), create: true, Ct).WaitAsync(_wait, Ct)).IsSuccess.ShouldBeTrue("the alarm gates were released");
    }

    [Fact]
    public async Task CFG_I_007_Quick_edit_via_PATCH_devices_creates_a_version()
    {
        await using var node = await StartAsync("i007");
        var (_, door) = await SeedAsync(node);
        var router = node.Services.GetRequiredService<IRegistryQuickEditRouter>();
        var before = node.Registry.GetDevice(door).Value;

        var patch = new DevicePatch(Name: new Optional<LocalizedName?>(LocalizedName.Of("Front door")), Maintenance: new Optional<bool>(true));
        var result = await router.PatchDeviceAsync(door, patch, before.Version, _alice, Ct);

        result.Handled.ShouldBeTrue();
        result.Error.ShouldBeNull();
        result.AwaitingApproval.ShouldBeFalse();
        var device = node.Registry.GetDevice(door).Value;
        device.DisplayName!.Default.ShouldBe("Front door");
        device.Maintenance.ShouldBeTrue();
        device.Version.ShouldBe(before.Version + 1);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(1);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.version_entries WHERE version = 1", Ct)).ShouldBe(1);

        // A stale If-Match is a version conflict and writes nothing.
        var stale = await router.PatchDeviceAsync(door, patch, before.Version, _alice, Ct);
        stale.Handled.ShouldBeTrue();
        stale.Error.ShouldNotBeNull();
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task CFG_I_007_Quick_edit_of_a_type_that_needs_approval_waits_for_an_approver()
    {
        await using var node = await StartAsync("i007a", settings: new Dictionary<string, string?> { ["Configuration:ApprovalRequiredFor:0"] = "registry.device" });
        var (_, door) = await SeedAsync(node);
        var router = node.Services.GetRequiredService<IRegistryQuickEditRouter>();

        var result = await router.PatchDeviceAsync(door, new DevicePatch(Maintenance: new Optional<bool>(true)), null, _alice, Ct);

        result.Handled.ShouldBeTrue();
        result.AwaitingApproval.ShouldBeTrue();
        result.DraftId.ShouldNotBeNull();
        node.Registry.GetDevice(door).Value.Maintenance.ShouldBeFalse();
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task CFG_I_002_Crash_between_commit_and_CompleteApply_the_restart_loads_the_committed_state()
    {
        await using var node = await StartAsync("i002", crashAfterCommit: true);
        var lobby = Guid.CreateVersion7();
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.location", lobby, EntryOperation.Create, $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");

        (await PublishAsync(node, draft)).Status.ShouldBe(DraftStatus.Published);
        node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess.ShouldBeFalse("the node 'crashed' before the in-memory swap");
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(1);

        await node.RestartAsync(Ct);

        node.Registry.GetLocation(LocationId.From(lobby)).Value.Name.Default.ShouldBe("Lobby");
        (await Versions(node).GetAsync(1, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task CFG_I_003_Concurrent_publishes_are_serialised()
    {
        await using var node = await StartAsync("i003");
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.CreateVersion7()).ToList();
        var drafts = new List<Draft>();
        foreach (var id in ids)
        {
            var draft = await NewDraftAsync(node);
            drafts.Add(await SetAsync(node, draft, "registry.location", id, EntryOperation.Create, $$"""{"name":{"default":"Room {{id:N}}"},"kind":"room","parentId":"{{node.Root.Value}}"}"""));
        }

        var outcomes = await Task.WhenAll(drafts.Select(d => PublishAsync(node, d)));

        outcomes.Select(o => o.Version!.Value).Order().ShouldBe([1L, 2L, 3L, 4L]);
        ids.ShouldAllBe(id => node.Registry.GetLocation(LocationId.From(id)).IsSuccess);
        (await node.ScalarAsync<long>("SELECT count(DISTINCT draft_id) FROM wp_config.versions", Ct)).ShouldBe(4);
    }

    [Fact]
    public async Task CFG_I_004_Conflict_and_merge_with_two_configurators()
    {
        await using var node = await StartAsync("i004");
        var lobby = Guid.CreateVersion7();
        var create = await NewDraftAsync(node);
        create = await SetAsync(node, create, "registry.location", lobby, EntryOperation.Create, $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");
        await PublishAsync(node, create);
        var root = node.Root.Value;

        // Alice renames, Bob changes the kind; Bob publishes first.
        var alice = await NewDraftAsync(node, _alice);
        alice = await SetAsync(node, alice, "registry.location", lobby, EntryOperation.Update, $$"""{"name":{"default":"Main lobby"},"kind":"zone","parentId":"{{root}}"}""", 1, _alice);
        var bob = await NewDraftAsync(node, _bob);
        bob = await SetAsync(node, bob, "registry.location", lobby, EntryOperation.Update, $$"""{"name":{"default":"Lobby"},"kind":"room","parentId":"{{root}}"}""", 1, _bob);
        await PublishAsync(node, bob, _bob);

        var publisher = node.Services.GetRequiredService<IDraftPublisher>();
        var refused = await publisher.PublishDraftAsync(alice.Id, _alice, alice.Version, null, null, Ct);
        refused.Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
        alice = (await Drafts(node).GetAsync(alice.Id, _alice, Ct)).Value;

        var rebased = (await publisher.RebaseEntryAsync(alice.Id, _alice, alice.Version, alice.Entries[0].EntryId, null, Ct)).Value;
        rebased.Conflicts.ShouldBeEmpty();
        rebased.LiveVersion.ShouldBe(2);
        await PublishAsync(node, rebased.Draft, _alice);

        var location = node.Registry.GetLocation(LocationId.From(lobby)).Value;
        location.Name.Default.ShouldBe("Main lobby");
        location.Kind.ShouldBe(LocationKind.Room);
    }

    [Theory]
    [InlineData("registry.device")]
    [InlineData("registry.server")]
    public async Task CFG_I_038_A_change_of_something_deleted_meanwhile_is_refused_by_the_draft_and_named(string type)
    {
        await using var node = await StartAsync("i038" + type[^6..]);
        var (server, door) = await SeedAsync(node);
        var id = type == "registry.server" ? server.Value : door.Value;
        var live = RegistryDocuments.Load(node.Registry, type, id)!;
        var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
        edited["name"] = JsonSerializer.SerializeToElement(new { @default = "New name" });
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, type, id, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);
        (await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch([new RegistryChange.DeleteServer(server, DeleteDevices: true)]),
            new ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();

        var refused = (await node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, _alice, draft.Version, null, null, Ct)).Error;

        var open = (await Drafts(node).GetAsync(draft.Id, _alice, Ct)).Value;
        refused.Code.Value.ShouldBe(ConfigurationErrors.PublishInvalid);
        var problem = open.Problems.Single(p => p.Code == ConfigurationErrors.EntryInvalid);
        problem.Object.ShouldBe(new ConfigObjectRef(type, id));
        problem.Args["reason"].ShouldBe("not_found");
        open.Status.ShouldBe(DraftStatus.Open);
        node.Registry.GetServer(server).IsSuccess.ShouldBeFalse("it is not brought back");
    }

    [Fact]
    public async Task CFG_I_005_Rollback_end_to_end_restores_the_previous_device()
    {
        await using var node = await StartAsync("i005");
        var (_, door) = await SeedAsync(node);
        var before = node.Registry.GetDevice(door).Value;
        var wing = Guid.CreateVersion7();
        var live = RegistryDocuments.Load(node.Registry, "registry.device", door.Value)!;
        var edited = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(live.Content)!;
        edited["maintenance"] = JsonSerializer.SerializeToElement(true);
        edited["name"] = JsonSerializer.SerializeToElement(new { @default = "Door (works)" });
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.device", door.Value, EntryOperation.Update, JsonSerializer.Serialize(edited), live.Version);
        draft = await SetAsync(node, draft, "registry.location", wing, EntryOperation.Create, $$"""{"name":{"default":"Wing"},"kind":"building","parentId":"{{node.Root.Value}}"}""");
        await PublishAsync(node, draft);
        node.Registry.GetDevice(door).Value.Maintenance.ShouldBeTrue();

        var rollbackId = (await Versions(node).CreateRollbackDraftAsync(1, _bob, restore: false, Ct)).Value;
        var rollback = (await Drafts(node).GetAsync(rollbackId, _bob, Ct)).Value;
        (await PublishAsync(node, rollback, _bob)).Version.ShouldBe(2);

        var after = node.Registry.GetDevice(door).Value;
        after.Maintenance.ShouldBe(before.Maintenance);
        after.DisplayName?.Default.ShouldBe(before.DisplayName?.Default);
        node.Registry.GetLocation(LocationId.From(wing)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task CFG_I_005_Rollback_end_to_end_restores_the_previous_rule_and_device()
    {
        await using var node = await StartAsync("i005alm", alarms: true);
        var (_, door) = await SeedAsync(node);
        var rules = node.Services.GetRequiredService<AlarmRuleService>();
        var rule = (await rules.SaveAsync(ForcedRule("it.cfg.rollback"), create: true, Ct)).Value;
        var liveRule = (await Type(node, AlarmDocuments.RuleType).LoadAsync(rule.Id.Value, Ct))!;
        var editedRule = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(liveRule.Content)!;
        editedRule["priority"] = JsonSerializer.SerializeToElement(50);
        editedRule["enabled"] = JsonSerializer.SerializeToElement(false);
        var liveDevice = RegistryDocuments.Load(node.Registry, "registry.device", door.Value)!;
        var editedDevice = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(liveDevice.Content)!;
        editedDevice["maintenance"] = JsonSerializer.SerializeToElement(true);
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Update, JsonSerializer.Serialize(editedRule), liveRule.Version);
        draft = await SetAsync(node, draft, "registry.device", door.Value, EntryOperation.Update, JsonSerializer.Serialize(editedDevice), liveDevice.Version);
        await PublishAsync(node, draft);
        rules.Get(rule.Id).Value.Priority.ShouldBe(50);
        node.Registry.GetDevice(door).Value.Maintenance.ShouldBeTrue();

        var rollbackId = (await Versions(node).CreateRollbackDraftAsync(1, _bob, restore: false, Ct)).Value;
        var rollback = (await Drafts(node).GetAsync(rollbackId, _bob, Ct)).Value;
        (await PublishAsync(node, rollback, _bob)).Version.ShouldBe(2);

        var restored = rules.Get(rule.Id).Value;
        restored.Priority.ShouldBe(rule.Priority);
        restored.Enabled.ShouldBeTrue();
        restored.Version.ShouldBe(3);
        node.Services.GetRequiredService<Watchpoint.Alarms.RuleSet>().Index.Rules.Single(r => r.Rule.Id == rule.Id).Rule.Priority.ShouldBe(rule.Priority);
        (await node.ScalarAsync<long>("SELECT version FROM wp_alarms.rules WHERE id = @id", Ct, ("id", rule.Id.Value))).ShouldBe(3);
        node.Registry.GetDevice(door).Value.Maintenance.ShouldBeFalse();
    }

    [Fact]
    public async Task CFG_I_006_Scheduled_publish_end_to_end()
    {
        await using var node = await StartAsync("i006");
        var lobby = Guid.CreateVersion7();
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.location", lobby, EntryOperation.Create, $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");

        var at = DateTimeOffset.UtcNow.AddSeconds(2);
        var outcome = (await node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, _alice, draft.Version, "at night", at, Ct)).Value;

        outcome.Status.ShouldBe(DraftStatus.Scheduled);
        node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess.ShouldBeFalse();
        await Eventually.UntilAsync(() => node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess, _wait, "published at its time", ct: Ct);
        (await node.ScalarAsync<string>("SELECT comment FROM wp_config.versions WHERE version = 1", Ct)).ShouldBe("at night");
        (await node.ScalarAsync<string>("SELECT status FROM wp_config.drafts WHERE id = @id", Ct, ("id", draft.Id.Value))).ShouldBe("Published");
    }

    [Fact]
    public async Task CFG_I_018_A_scheduled_publish_missed_while_the_node_was_down_is_done_once_after_the_start()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "cfg-i018", new NodeOptions([new SchedulingModule(), new ConfigurationModule()], new Dictionary<string, string?>(),
            services => services.TryAddSingleton<IConfigurationAuthorizer, AllowAll>()), Ct);
        var lobby = Guid.CreateVersion7();
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.location", lobby, EntryOperation.Create, $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");
        var publisher = node.Services.GetRequiredService<IDraftPublisher>();
        (await publisher.PublishDraftAsync(draft.Id, _alice, draft.Version, null, DateTimeOffset.UtcNow.AddHours(1), Ct)).Value.Status.ShouldBe(DraftStatus.Scheduled);

        // Its time passes while the node is down.
        await node.ScalarAsync<object>("UPDATE wp_config.drafts SET publish_at = now() - interval '10 minutes' WHERE id = @id RETURNING 1", Ct, ("id", draft.Id.Value));
        await node.RestartAsync(Ct);

        await Eventually.UntilAsync(() => node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess, _wait, "published after the start", ct: Ct);
        await Eventually.UntilAsync(async () => await node.ScalarAsync<long>("SELECT count(*) FROM wp_scheduling.trigger_state WHERE owner = 'config' AND key = @key", Ct,
            ("key", "draft:" + draft.Id.Value.ToString("D"))) == 1, _wait, "stored as done", ct: Ct);

        node.Logs.WithEventId(2351).Count().ShouldBe(1, "caught up");

        await node.RestartAsync(Ct);
        await Eventually.UntilAsync(() => node.Logs.WithEventId(2359).Any(), _wait, "the triggers fire again", ct: Ct);
        node.Logs.WithEventId(2351).ShouldBeEmpty("not once more after the second start");
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task CFG_I_008_Approval_end_to_end()
    {
        await using var node = await StartAsync("i008", settings: new Dictionary<string, string?> { ["Configuration:ApprovalRequiredFor:0"] = "registry.location" });
        var lobby = Guid.CreateVersion7();
        var draft = await NewDraftAsync(node);
        draft = await SetAsync(node, draft, "registry.location", lobby, EntryOperation.Create, $$"""{"name":{"default":"Lobby"},"kind":"zone","parentId":"{{node.Root.Value}}"}""");
        var publisher = node.Services.GetRequiredService<IDraftPublisher>();

        (await publisher.PublishDraftAsync(draft.Id, _alice, draft.Version, "please check", null, Ct)).Value.Status.ShouldBe(DraftStatus.AwaitingApproval);
        (await node.ScalarAsync<string>("SELECT status FROM wp_config.drafts WHERE id = @id", Ct, ("id", draft.Id.Value))).ShouldBe("AwaitingApproval");
        node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess.ShouldBeFalse();
        (await publisher.ApproveAsync(draft.Id, _alice, Ct)).Error.Code.Value.ShouldBe(ConfigurationErrors.ApprovalSelfForbidden);

        var approved = (await publisher.ApproveAsync(draft.Id, _bob, Ct)).Value;

        approved.ShouldBe(new PublishOutcome(DraftStatus.Published, 1));
        node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess.ShouldBeTrue();
        (await node.ScalarAsync<string>("SELECT comment FROM wp_config.versions WHERE version = 1", Ct)).ShouldBe("please check");
    }

    [Fact]
    public async Task CFG_I_027_Discovered_devices_are_imported_with_a_draft_after_an_approval()
    {
        await using var node = await StartAsync("i027", settings: new Dictionary<string, string?> { ["Configuration:ApprovalRequiredFor:0"] = "registry.device" });
        var (serverId, _) = await SeedAsync(node);
        var server = node.Registry.GetServer(serverId).Value;
        await node.StoreConnectionAsync(server.ConnectionId, Ct);
        var reconciler = node.Services.GetRequiredService<IInventoryReconciler>();
        TypeRef door = new(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), reader = new(TypeId.FromTrusted("ac.reader"), SemVersion.Parse("1.0.0").Value);
        async Task ReportAsync(params string[] natives) => (await reconciler.ReconcileAsync(server.ConnectionId, new InventoryReport([],
            [.. natives.Select(n => new InventoryDevice(n, server.NativeId, n.StartsWith("reader", StringComparison.Ordinal) ? "door-2" : null, n.StartsWith("reader", StringComparison.Ordinal) ? reader : door,
                "Vendor " + n, new Dictionary<string, WpValue>(), new HashSet<CapabilityId>(), []))], IsComplete: true), new ReconcileOptions(false, node.Root), Ct)).IsSuccess.ShouldBeTrue();
        async Task<string> ListAsync() => string.Join(" ", (await reconciler.GetDiscoveredAsync(server.ConnectionId, null, Ct)).OrderBy(d => d.NativeId).Select(d => $"{d.NativeId}:{d.Status}"));
        async Task<Draft> AddAsync(Draft draft, params string[] natives)
        {
            var added = await node.Services.GetRequiredService<DiscoveredToDraft>().AddAsync(draft.Id, draft.Owner, draft.Version, server.ConnectionId, new Watchpoint.Registry.Contracts.ImportRequest(natives), Ct);
            added.IsSuccess.ShouldBeTrue(added.IsSuccess ? null : added.Error.Code.Value);
            (added.Value.Added, added.Value.Draft.Problems.Count).ShouldBe((natives.Length, 0));
            return added.Value.Draft;
        }

        var publisher = node.Services.GetRequiredService<IDraftPublisher>();
        async Task<Result<PublishOutcome>> ApprovedAsync(Draft draft)
        {
            (await publisher.PublishDraftAsync(draft.Id, _alice, draft.Version, null, null, Ct)).Value.Status.ShouldBe(DraftStatus.AwaitingApproval);
            return await publisher.ApproveAsync(draft.Id, _bob, Ct);
        }

        // A child with its parent.
        await ReportAsync("door-1", "door-2", "door-3", "door-4", "reader-1");
        var first = await AddAsync(await NewDraftAsync(node), "reader-1", "door-2");
        node.Registry.FindDeviceByNativeId(serverId, "door-2").IsSuccess.ShouldBeFalse();
        var ids = first.Entries.ToDictionary(e => e.Content!.Value.GetProperty("nativeId").GetString()!, e => e.Ref.Id);
        (await ApprovedAsync(first)).Value.ShouldBe(new PublishOutcome(DraftStatus.Published, 1));
        var parent = node.Registry.FindDeviceByNativeId(serverId, "door-2").Value;
        var child = node.Registry.FindDeviceByNativeId(serverId, "reader-1").Value;
        (parent.Id.Value, child.Id.Value, child.ParentId, child.Type, child.VendorName, child.LocationId).ShouldBe((ids["door-2"], ids["reader-1"], parent.Id, reader, "Vendor reader-1", node.Root));
        (await ListAsync()).ShouldBe("door-2:Imported door-3:New door-4:New reader-1:Imported");
        (await node.ScalarAsync<string>("SELECT after->>'nativeId' FROM wp_config.version_entries WHERE object_id = @id", Ct, ("id", child.Id.Value))).ShouldBe("reader-1");

        // Gone from discovery between the draft and its approval: a problem, and nothing is written.
        var second = await AddAsync(await NewDraftAsync(node), "door-3", "door-4");
        await ReportAsync("door-1", "door-2", "door-4", "reader-1");
        var refused = (await ApprovedAsync(second)).Error;
        refused.Code.Value.ShouldBe(ConfigurationErrors.PublishInvalid);
        (await Drafts(node).GetAsync(second.Id, _alice, Ct)).Value.Problems.Select(p => p.Code).ShouldBe(["registry.discovered.not_found"]);
        (await ListAsync()).ShouldBe("door-2:Imported door-4:New reader-1:Imported");

        // The same after the check, in the transaction itself: the applier looks again, and a refusal leaves the list as it was.
        var applier = node.Services.GetServices<IConfigApplier>().Single(a => a.Module == "Registry");
        await using (var connection = new NpgsqlConnection(node.Database.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            var applied = await applier.PrepareApplyAsync([.. second.Entries], connection, transaction, new ConfigApplyContext(_alice, ChangeSetId.New(), 1, null), Ct);
            applied.Error.Code.Value.ShouldBe("registry.discovered.not_found");
            await transaction.RollbackAsync(Ct);
        }

        (await ListAsync()).ShouldBe("door-2:Imported door-4:New reader-1:Imported");

        // Undoing the import deletes the devices; they can be imported again, but no rollback invents them.
        var undo = (await Versions(node).CreateRollbackDraftAsync(1, _alice, restore: false, Ct)).Value;
        (await ApprovedAsync((await Drafts(node).GetAsync(undo, _alice, Ct)).Value)).Value.Version.ShouldBe(2);
        node.Registry.FindDeviceByNativeId(serverId, "door-2").IsSuccess.ShouldBeFalse();
        var redo = (await Drafts(node).GetAsync((await Versions(node).CreateRollbackDraftAsync(2, _alice, restore: false, Ct)).Value, _alice, Ct)).Value;
        (await ApprovedAsync(redo)).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishInvalid);
        await ReportAsync("door-1", "door-2", "door-4", "reader-1");
        (await ListAsync()).ShouldBe("door-2:New door-4:New reader-1:New");

        // Written by hand, the child with the smaller id: it is applied before its parent.
        Guid childId = Guid.CreateVersion7(), parentId = Guid.CreateVersion7();
        string Document(string native, TypeRef type) =>
            $$"""{"type":"{{type}}","serverId":"{{serverId.Value}}","connectionId":"{{server.ConnectionId.Value}}","nativeId":"{{native}}","locationId":"{{node.Root.Value}}"}""";
        var byHand = await SetAsync(node, await NewDraftAsync(node), "registry.device", childId, EntryOperation.Create, Document("reader-1", reader));
        byHand.Problems.Select(p => p.Code).ShouldBe(["registry.discovered.parent_missing"]);
        byHand = await SetAsync(node, byHand, "registry.device", parentId, EntryOperation.Create, Document("door-2", door));
        (await ApprovedAsync(byHand)).Value.Version.ShouldBe(3);
        node.Registry.GetDevice(DeviceId.From(childId)).Value.ParentId!.Value.Value.ShouldBe(parentId);
        node.Registry.FindDeviceByNativeId(serverId, "reader-1").IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task CFG_I_029_Nested_locations_are_created_from_the_outside_and_deleted_from_the_inside_whatever_their_ids()
    {
        await using var node = await StartAsync("i029");
        Guid[] sorted = [.. Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).Order()];
        Guid[] ids = [sorted[1], sorted[0], sorted[2]];
        var draft = await NewDraftAsync(node);
        for (var i = 0; i < ids.Length; i++)
        {
            draft = await SetAsync(node, draft, "registry.location", ids[i], EntryOperation.Create,
                $$"""{"name":{"default":"L{{i}}"},"kind":"zone","parentId":"{{(i == 0 ? node.Root.Value : ids[i - 1])}}"}""");
        }

        (await PublishAsync(node, draft)).Version.ShouldBe(1);
        var undo = (await Versions(node).CreateRollbackDraftAsync(1, _alice, restore: false, Ct)).Value;
        (await PublishAsync(node, (await Drafts(node).GetAsync(undo, _alice, Ct)).Value)).Version.ShouldBe(2);
        ids.ShouldAllBe(id => !node.Registry.GetLocation(LocationId.From(id)).IsSuccess);
    }

    private Task<ConnectionNode> StartAsync(string name, bool crashAfterCommit = false, Dictionary<string, string?>? settings = null, bool alarms = false) =>
        ConnectionNode.StartAsync(postgres, "cfg-" + name, new NodeOptions(
            alarms ? [new StateModule(), new HistoryModule(), new EventsModule(), new AlarmsModule(), new ConfigurationModule()] : [new ConfigurationModule()],
            settings ?? [],
            services =>
            {
                services.TryAddSingleton<IConfigurationAuthorizer, AllowAll>();
                services.AddScheduling();
            },
            crashAfterCommit ? services =>
            {
                // The registry's applier "crashes" between the commit and its in-memory swap.
                services.RemoveAll<IConfigApplier>();
                services.AddSingleton<IConfigApplier>(sp => new CrashBeforeComplete(ActivatorUtilities.CreateInstance<RegistryConfigApplier>(sp)));
            }
    : null), Ct);

    private static NewConnection Simulator(ConnectionNode node) => new(
        LocalizedName.Of("Simulator"), PackageId.FromTrusted(SimulatorPackage.Id), null, "sim.server",
        JsonSerializer.SerializeToElement(new { profile = "office", doors = 2, areas = 1, zonesPerArea = 1, seed = 3, commandLatency = "PT0S" }),
        new Dictionary<string, string>(), node.Root, AutoImport: false, StartNow: false);

    private static async Task<(ServerId Server, DeviceId Door)> SeedAsync(ConnectionNode node)
    {
        var server = ServerId.New();
        var door = DeviceId.New();
        var result = await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch(
        [
            new RegistryChange.UpsertServer(new Server(server, new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value), ConnectionId.New(),
                null, "srv-1", null, "Server", node.Root, [], new Dictionary<string, WpValue>(), true, false, 0)),
            new RegistryChange.UpsertDevice(new Device(door, new TypeRef(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), server, null, "door-1",
                LocalizedName.Of("Door"), "Door 1", node.Root, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(),
                null, true, false, false, default, 0)),
        ]), new ChangeContext(null, "test"), Ct);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        return (server, door);
    }

    /// <summary>A rule on the doors' forced event (it compiles against the standard library).</summary>
    private static AlarmRule ForcedRule(string key) => new()
    {
        Id = AlarmRuleId.New(),
        Key = key,
        Name = LocalizedName.Of(key),
        Scope = new RuleScope { TypeKeys = ["ac.door"] },
        Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
        Priority = 300,
        Lifecycle = new LifecyclePolicy(),
    };

    private static IConfigurableObjectType Type(ConnectionNode node, string type) => node.Services.GetRequiredService<IConfigObjectTypeRegistry>().Find(type)!;

    private static IDraftService Drafts(ConnectionNode node) => node.Services.GetRequiredService<IDraftService>();

    private static IVersionService Versions(ConnectionNode node) => node.Services.GetRequiredService<IVersionService>();

    private static async Task<Draft> NewDraftAsync(ConnectionNode node, UserId? owner = null) =>
        (await Drafts(node).CreateAsync(LocalizedName.Of("Test"), owner ?? _alice, Ct)).Value;

    private static async Task<Draft> SetAsync(ConnectionNode node, Draft draft, string type, Guid id, EntryOperation op, string json, long? baseVersion = null,
        UserId? actor = null)
    {
        var result = await Drafts(node).SetEntryAsync(draft.Id, actor ?? draft.Owner, draft.Version,
            new EntryRequest(new ConfigObjectRef(type, id), op, baseVersion, JsonDocument.Parse(json).RootElement.Clone()), Ct);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        return result.Value.Draft;
    }

    private static async Task<PublishOutcome> PublishAsync(ConnectionNode node, Draft draft, UserId? actor = null)
    {
        var current = (await Drafts(node).GetAsync(draft.Id, draft.Owner, Ct)).Value;
        var result = await node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(current.Id, actor ?? current.Owner, current.Version, null, null, Ct);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value + " " + string.Join(",", result.Error.Args.Select(a => a.Key + "=" + a.Value))
            + Environment.NewLine + node.Problems());
        return result.Value;
    }

    private static async Task<List<LogRecord>> ReadCfgAsync(ConnectionNode node)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var records = new List<LogRecord>();
        await foreach (var record in node.Services.GetRequiredService<IEventLogReader>().ReadGlobalAsync(LogStream.Cfg, 1, timeout.Token))
        {
            records.Add(record);
        }

        return records;
    }

    private sealed class AllowAll : IConfigurationAuthorizer
    {
        public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) => ValueTask.FromResult(true);
    }

    /// <summary>Prepares through the registry, then throws before its in-memory swap (and does not reload).</summary>
    private sealed class CrashBeforeComplete(RegistryConfigApplier inner) : IConfigApplier
    {
        public string Module => inner.Module;

        public Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
            ConfigApplyContext context, CancellationToken ct) => inner.PrepareApplyAsync(entries, connection, transaction, context, ct);

        public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct) =>
            throw new InvalidOperationException("crash after commit");

        public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct) => inner.AbortApplyAsync(context, ct);

        public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
