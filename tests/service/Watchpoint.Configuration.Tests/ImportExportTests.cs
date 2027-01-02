using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.ImportExport;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Xunit;
using static Watchpoint.Configuration.Tests.ConfigHarness;

namespace Watchpoint.Configuration.Tests;

[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class ImportExportTests
{
    private const string Site = "registry.site";
    private const string Location = "registry.location";
    private const string Family = "registry.tagFamily";
    private const string Tag = "registry.tag";
    private const string Server = "registry.server";
    private const string Device = "registry.device";
    private const string Link = "registry.link";
    private const string Connection = "integrations.connection";
    private const string Sketch = "test.sketch";
    private const string Stencil = "test.stencil";
    private static readonly CancellationToken _ct = CancellationToken.None;

    private static string LocationJson(string name, long? parent = null) =>
        $$"""{"name":{"default":"{{name}}"}{{(parent is null ? string.Empty : $",\"parentId\":\"{Id(parent.Value)}\"")}}}""";

    private static string ServerJson(long location, long connection = 40) =>
        $$"""{"type":"ac.panel@1.0.0","connectionId":"{{Id(connection)}}","locationId":"{{Id(location)}}"}""";

    private static string DeviceJson(string name, long server, long location, long? parent = null, params long[] tags) =>
        $$"""{"name":{"default":"{{name}}"},"type":"ac.door@1.0.0","serverId":"{{Id(server)}}","locationId":"{{Id(location)}}"{{(parent is null ? string.Empty : $",\"parentId\":\"{Id(parent.Value)}\"")}},"tags":[{{string.Join(",", tags.Select(t => $"\"{Id(t)}\""))}}],"enabled":true}""";

    /// <summary>
    /// Site 1; locations 10 (Campus) ⊃ 11 (Building A), 12 (Annex); tag family 30 "status" with tags 31 "critical", 32 "spare";
    /// connection 40 with a password; servers 20 (in 11) and 21 (in 12); devices 50 (in 11, tag 31), 51 (in 11, child of 50),
    /// 52 (in 12, server 21); link 60 from 50 to 52.
    /// </summary>
    private static ConfigHarness Fixture()
    {
        var h = new ConfigHarness();
        Fill(h);
        return h;
    }

    private static void Fill(ConfigHarness h)
    {
        var s = h.Source;
        s.Put(Site, Id(1), 1, """{"name":{"default":"Main site"}}""");
        s.Put(Location, Id(10), 1, LocationJson("Campus"));
        s.Put(Location, Id(11), 1, LocationJson("Building A", 10));
        s.Put(Location, Id(12), 1, LocationJson("Annex"));
        s.Put(Family, Id(30), 1, """{"key":"status","name":{"default":"Status"}}""");
        s.Put(Tag, Id(31), 1, $$"""{"key":"critical","name":{"default":"Critical"},"familyId":"{{Id(30)}}"}""");
        s.Put(Tag, Id(32), 1, $$"""{"key":"spare","name":{"default":"Spare"},"familyId":"{{Id(30)}}"}""");
        s.Put(Connection, Id(40), 3, """{"name":{"default":"Panel"},"package":"acme.panel","settings":{"host":"10.0.0.5","password":{"$secretRef":"0195f0a2-0000-7000-8000-000000000001"}}}""");
        s.Put(Server, Id(20), 1, ServerJson(11));
        s.Put(Server, Id(21), 1, ServerJson(12));
        s.Put(Device, Id(50), 4, DeviceJson("Door 1", 20, 11, null, 31));
        s.Put(Device, Id(51), 1, DeviceJson("Reader 1", 20, 11, 50));
        s.Put(Device, Id(52), 1, DeviceJson("Door 2", 21, 12));
        s.Put(Link, Id(60), 1, $$"""{"from":"{{Id(50)}}","to":"{{Id(52)}}","kind":"controls"}""");
    }

    private static IEnumerable<ConfigObjectRef> Refs(ConfigBundle bundle) => bundle.Objects.Select(o => new ConfigObjectRef(o.Type, o.Id));

    private static string Text(JsonElement content, string pointer) => JsonPointers.TryGet(content, pointer, out var value) ? value.ToString() : "<missing>";

    [Fact]
    public async Task CFG_U_187_Devices_that_a_script_defines_stay_out_of_an_export()
    {
        var h = Fixture();
        h.Source.Put(Server, Id(22), 1, $$"""{"type":"virtual.server@1.0.0","connectionId":"{{Id(41)}}","locationId":"{{Id(11)}}"}""");
        h.Source.Put(Device, Id(53), 1, DeviceJson("Count", 22, 11));
        h.Source.Put(Link, Id(61), 1, $$"""{"from":"{{Id(50)}}","to":"{{Id(53)}}","kind":"controls"}""");

        var types = (await h.ImportExport.ExportAsync(new ExportRequest(Types: [Server, Device, Link]), Alice, _ct)).ShouldBeSuccess();
        Refs(types).Where(r => r.Type is Server or Device or Link).Select(r => r.Id).ShouldBe([Id(20), Id(21), Id(50), Id(51), Id(52), Id(60)], ignoreOrder: true);
        var place = (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(11)), Alice, _ct)).ShouldBeSuccess();
        Refs(place).ShouldNotContain(r => r.Id == Id(22) || r.Id == Id(53) || r.Id == Id(61));

        // Asked for by name: the bundle says that something is missing.
        var chosen = (await h.ImportExport.ExportAsync(new ExportRequest(Objects: [new ConfigObjectRef(Device, Id(50)), new ConfigObjectRef(Device, Id(53))]), Alice, _ct)).ShouldBeSuccess();
        (chosen.Incomplete, Refs(chosen).Any(r => r.Id == Id(53))).ShouldBe((true, false));
    }

    [Fact]
    public async Task CFG_U_107_Exports_and_imports_leave_a_trace_and_no_export_leaves_without()
    {
        var h = Fixture();
        var bundle = (await h.ImportExport.ExportAsync(new ExportRequest(Types: [Tag]), Alice, _ct)).ShouldBeSuccess();
        var csv = (await h.ImportExport.ExportTableAsync(Device, TableFormat.Csv, "en", Alice, _ct)).ShouldBeSuccess();
        h.Audit.Others.Select(o => (o.What, o.Actor, o.Detail)).ShouldBe([("exported", Alice, "bundle"), ("exported", Alice, "csv")]);
        h.Audit.Others[0].Objects.ShouldBe(Refs(bundle));
        h.Audit.Others[1].Objects.ShouldBe([Ref(Device, 50), Ref(Device, 51), Ref(Device, 52)], ignoreOrder: true);

        // What nobody got is no export, and a check is no import.
        h.Authorizer.Denied.Add((Bob, "config.registry.view"));
        (await h.ImportExport.ExportTableAsync(Device, TableFormat.Csv, "en", Bob, _ct)).ShouldFailWith("common.forbidden");
        var file = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(csv).Replace("Door 1", "Gate 1", StringComparison.Ordinal));
        await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, file, dryRun: true, Alice, _ct);
        h.Audit.Others.Count.ShouldBe(2);

        (await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, file, dryRun: false, Alice, _ct)).ShouldBeSuccess().Draft.ShouldNotBeNull();
        h.Source.Put(Tag, Id(31), 2, $$"""{"key":"critical","name":{"default":"Vital"},"familyId":"{{Id(30)}}"}""");
        (await h.ImportExport.ImportAsync(bundle, new ImportRequest(ImportMode.SameSite, false, null, null), Alice, _ct)).ShouldBeSuccess();
        h.Audit.Others.Skip(2).Select(o => (o.What, o.Actor, o.Detail, o.Objects.Single())).ShouldBe([("imported", Alice, "csv", Ref(Device, 50)), ("imported", Alice, "bundle", Ref(Tag, 31))]);

        // No audit: the data stays here; an import, which is only a draft, goes on.
        h.Audit.Fail = true;
        await Should.ThrowAsync<InvalidOperationException>(() => h.ImportExport.ExportAsync(new ExportRequest(Types: [Tag]), Alice, _ct));
        await Should.ThrowAsync<InvalidOperationException>(() => h.ImportExport.ExportTableAsync(Device, TableFormat.Xlsx, "en", Alice, _ct));
        (await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, file, dryRun: false, Alice, _ct)).ShouldBeSuccess();
    }

    [Fact]
    public async Task CFG_U_159_A_file_with_more_changes_than_a_draft_holds_is_refused_when_it_is_checked()
    {
        var h = new ConfigHarness(new ConfigurationSettings { MaxDraftEntries = 3 });
        byte[] Table(int rows) => Encoding.UTF8.GetBytes("id,/key,/name/default\n" + string.Concat(Enumerable.Range(0, rows).Select(i => $",tag-{i},Tag {i}\n")));
        ConfigBundle Bundle(int objects) => new(h.Time.GetUtcNow(), new BundleSite(Id(1), "Site"), [.. Enumerable.Range(0, objects)
            .Select(i => new BundleObject(Location, Id(100 + i), 1, Doc(LocationJson($"L{i}"))))]);
        (await h.ImportExport.ImportTableAsync(Tag, TableFormat.Csv, Table(3), dryRun: true, Alice, _ct)).ShouldBeSuccess().Creates.ShouldBe(3);
        (await h.ImportExport.ImportAsync(Bundle(3), new ImportRequest(ImportMode.SameSite, DryRun: true), Alice, _ct)).ShouldBeSuccess().Creates.ShouldBe(3);

        foreach (var dryRun in new[] { true, false })
        {
            (await h.ImportExport.ImportTableAsync(Tag, TableFormat.Csv, Table(4), dryRun, Alice, _ct)).ShouldFailWith("config.draft.too_large").Args["max"].ShouldBe(3);
            (await h.ImportExport.ImportAsync(Bundle(4), new ImportRequest(ImportMode.SameSite, dryRun), Alice, _ct)).ShouldFailWith("config.draft.too_large").Args["max"].ShouldBe(3);
        }

        (await h.Drafts.ListAsync(Alice, mine: true, _ct)).ShouldBeEmpty("no draft is left behind");
    }

    [Fact]
    public async Task CFG_U_182_What_is_placed_at_an_exported_location_comes_with_it_and_with_what_it_uses()
    {
        var h = new ConfigHarness(extra: [new DrawingType(Sketch, "place"), new DrawingType(Stencil, null)]);
        Fill(h);
        Put(h, Sketch, 70, $$"""{"place":"{{Id(11)}}","uses":["{{Id(80)}}"]}""");
        Put(h, Sketch, 71, $$"""{"place":"{{Id(12)}}","uses":["{{Id(81)}}"]}""");
        Put(h, Sketch, 72, """{"uses":[]}""");
        Put(h, Stencil, 80, """{"uses":[]}""");
        Put(h, Stencil, 81, """{"uses":[]}""");

        // Of a building that is under the location: its drawing and the stencil this uses, not those of elsewhere or of no place.
        var bundle = (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(10)), Alice, _ct)).ShouldBeSuccess();
        Refs(bundle).Where(r => r.Type is Sketch or Stencil).ShouldBe([Ref(Sketch, 70), Ref(Stencil, 80)]);
        bundle.Incomplete.ShouldBeFalse();
        JsonDocument.Parse(ConfigBundleJson.Write(bundle)).RootElement.TryGetProperty("incomplete", out _).ShouldBeFalse();

        // The stencil is a dependency, as it is of a drawing that is chosen itself; a drawing that is only linked is none.
        Put(h, Sketch, 73, $$"""{"uses":["{{Id(80)}}"],"links":["{{Id(71)}}"]}""");
        Refs((await h.ImportExport.ExportAsync(new ExportRequest(Objects: [Ref(Sketch, 73)]), Alice, _ct)).ShouldBeSuccess()).ShouldBe([Ref(Sketch, 73), Ref(Stencil, 80)]);
        Refs((await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(11), IncludeDependencies: false), Alice, _ct)).ShouldBeSuccess())
            .Where(r => r.Type is Sketch or Stencil).ShouldBe([Ref(Sketch, 70)]);

        // Nothing is missing on a site that had none of it.
        var target = new ConfigHarness(extra: [new DrawingType(Sketch, "place"), new DrawingType(Stencil, null)]);
        target.Source.Put(Connection, Id(40), 1, """{"name":{"default":"Panel"},"package":"acme.panel"}""");
        var report = (await target.ImportExport.ImportAsync(ConfigBundleJson.Parse(ConfigBundleJson.Write(bundle)).Value, new ImportRequest(ImportMode.OtherSite, DryRun: true), Alice, _ct)).ShouldBeSuccess();
        report.UnmappedReferences.Where(p => p.Object!.Value.Type is Sketch or Stencil).ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_183_An_export_says_that_something_was_left_out_and_not_what()
    {
        var h = new ConfigHarness(extra: [new DrawingType(Sketch, "place"), new DrawingType(Stencil, null)]);
        Fill(h);
        Put(h, Sketch, 70, $$"""{"place":"{{Id(11)}}","uses":["{{Id(80)}}"]}""");
        Put(h, Stencil, 80, """{"uses":[]}""");
        h.Authorizer.DeniedObjects.Add(("config.test.view", Ref(Sketch, 70)));

        var bundle = (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(10)), Alice, _ct)).ShouldBeSuccess();

        // Nor the stencil that only the drawing would have brought: nobody chose it, and it would tell of the drawing.
        Refs(bundle).Where(r => r.Type is Sketch or Stencil).ShouldBeEmpty();
        bundle.Incomplete.ShouldBeTrue();
        var json = Encoding.UTF8.GetString(ConfigBundleJson.Write(bundle));
        JsonDocument.Parse(json).RootElement.GetProperty("incomplete").GetBoolean().ShouldBeTrue();
        json.ShouldNotContain(Id(70).ToString());
        ConfigBundleJson.Parse(Encoding.UTF8.GetBytes(json)).ShouldBeSuccess().Incomplete.ShouldBeTrue();

        // What the person did not ask for is not missing.
        (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(12)), Alice, _ct)).ShouldBeSuccess().Incomplete.ShouldBeFalse();
    }

    private static void Put(ConfigHarness h, string type, long n, string json) => ((DrawingType)h.Types.Find(type)!).Live[Id(n)] = new ConfigDocument(Ref(type, n), 1, Doc(json));

    /// <summary>A module's type like a plan (with a place) or like a symbol of one (without): a document points at both without needing them.</summary>
    private sealed class DrawingType(string type, string? place) : IConfigurableObjectType
    {
        public SortedDictionary<Guid, ConfigDocument> Live { get; } = [];

        public string Type => type;

        public string Module => "Test";

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public JsonElement? Schema => null;

        public string? LocationProperty => place;

        public bool ExportedWithReferrers => place is null;

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted(access == ConfigAccess.View ? "config.test.view" : "config.test.edit");

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => Task.FromResult(Live.GetValueOrDefault(id));

        public IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, CancellationToken ct) => Live.Values.ToAsyncEnumerable();

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];

        public IReadOnlyList<ConfigObjectRef> GetSoftReferences(JsonElement content) => [.. Ids(content, "uses", Stencil), .. Ids(content, "links", Sketch)];

        private static IEnumerable<ConfigObjectRef> Ids(JsonElement content, string field, string type) =>
            content.TryGetProperty(field, out var list) ? list.EnumerateArray().Select(u => new ConfigObjectRef(type, u.GetGuid())) : [];
    }

    [Fact]
    public async Task CFG_U_055_A_bundle_exports_everything_under_a_location_with_its_dependencies()
    {
        var h = Fixture();

        var bundle = (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(10)), Alice, _ct)).ShouldBeSuccess();

        // Sub-locations and what refers to them (servers, devices, child devices, links); tags and their family as dependencies; catalogue order.
        Refs(bundle).ShouldBe([
            Ref(Location, 10), Ref(Location, 11), Ref(Family, 30), Ref(Tag, 31), Ref(Server, 20), Ref(Device, 50), Ref(Device, 51), Ref(Link, 60),
        ]);
        bundle.Site.ShouldBe(new BundleSite(Id(1), "Main site"));
        bundle.Objects.Single(o => o.Id == Id(50)).Version.ShouldBe(4);

        // Without dependencies; and objects the user may not view are left out.
        var bare = (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(10), IncludeDependencies: false), Alice, _ct)).ShouldBeSuccess();
        Refs(bare).ShouldNotContain(Ref(Tag, 31));
        Refs(bare).ShouldNotContain(Ref(Family, 30));
        h.Authorizer.DeniedObjects.Add(("config.registry.view", Ref(Device, 51)));
        Refs((await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(10)), Alice, _ct)).ShouldBeSuccess()).ShouldNotContain(Ref(Device, 51));

        // Selection by types and ids.
        Refs((await h.ImportExport.ExportAsync(new ExportRequest(Types: [Tag]), Alice, _ct)).ShouldBeSuccess()).ShouldBe([Ref(Family, 30), Ref(Tag, 31), Ref(Tag, 32)]);
        Refs((await h.ImportExport.ExportAsync(new ExportRequest(Objects: [Ref(Device, 52)]), Alice, _ct)).ShouldBeSuccess()).ShouldBe([Ref(Device, 52)]);
        (await h.ImportExport.ExportAsync(new ExportRequest(Types: ["registry.nothing"]), Alice, _ct)).ShouldFailWith("config.entry.invalid");
        (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(999)), Alice, _ct)).ShouldFailWith("config.entry.invalid");

        // The JSON form round-trips; malformed bundles are refused with a reason.
        var json = ConfigBundleJson.Write(bundle);
        using (var document = JsonDocument.Parse(json))
        {
            document.RootElement.GetProperty("format").GetString().ShouldBe("watchpoint.config-bundle");
            document.RootElement.GetProperty("version").GetInt32().ShouldBe(1);
        }

        var parsed = ConfigBundleJson.Parse(json).Value;
        parsed.Site.ShouldBe(bundle.Site);
        parsed.ExportedAt.ShouldBe(bundle.ExportedAt);
        parsed.Objects.Select(o => (o.Type, o.Id, o.Version)).ShouldBe(bundle.Objects.Select(o => (o.Type, o.Id, o.Version)));
        parsed.Objects.Zip(bundle.Objects).ShouldAllBe(p => JsonElement.DeepEquals(p.First.Content, p.Second.Content));
        ConfigBundleJson.Parse("""{"format":"other","version":1,"objects":[]}"""u8.ToArray()).ShouldFailWith("config.import.invalid_bundle").Args["reason"].ShouldBe("format");
        ConfigBundleJson.Parse("""{"format":"watchpoint.config-bundle","version":3,"objects":[]}"""u8.ToArray()).Error.Args["reason"].ShouldBe("version");
        ConfigBundleJson.Parse("""{"format":"watchpoint.config-bundle","version":1}"""u8.ToArray()).Error.Args["reason"].ShouldBe("objects");
        var bad = ConfigBundleJson.Parse("""{"format":"watchpoint.config-bundle","version":1,"objects":[{"type":"registry.tag","id":"nope","content":{}}]}"""u8.ToArray()).Error;
        bad.Args["reason"].ShouldBe("object");
        bad.Args["index"].ShouldBe(0);
        ConfigBundleJson.Parse("{"u8.ToArray()).Error.Args["reason"].ShouldBe("json");
    }

    [Fact]
    public async Task CFG_U_056_Secrets_are_never_exported()
    {
        var h = Fixture();

        var bundle = (await h.ImportExport.ExportAsync(new ExportRequest(Types: [Connection]), Alice, _ct)).ShouldBeSuccess();

        var connection = bundle.Objects.ShouldHaveSingleItem().Content;
        connection.GetProperty("settings").GetProperty("password").GetRawText().ShouldBe("""{"$secretRequired":true}""");
        connection.GetProperty("settings").GetProperty("host").GetString().ShouldBe("10.0.0.5");
        Encoding.UTF8.GetString(ConfigBundleJson.Write(bundle)).ShouldNotContain("$secretRef");

        // Back on the same site the live secret stays; another site must provide it, and its draft says so until it does.
        var same = (await h.ImportExport.ImportAsync(bundle, new ImportRequest(ImportMode.SameSite, DryRun: true), Alice, _ct)).ShouldBeSuccess();
        same.Unchanged.ShouldBe(1);
        same.Secrets.ShouldBeEmpty();

        var other = new ConfigHarness();
        var report = (await other.ImportExport.ImportAsync(bundle, new ImportRequest(ImportMode.OtherSite), Alice, _ct)).ShouldBeSuccess();
        var target = report.Items.ShouldHaveSingleItem().Target;
        report.Secrets.ShouldBe([new SecretToProvide(target, "/settings/password")]);
        var draft = (await other.Drafts.GetAsync(report.Draft!.Value, Alice, _ct)).ShouldBeSuccess();
        draft.Problems.ShouldContain(p => p.Code == "config.secret.required" && p.Object == target && p.Path == "/settings/password");
    }

    [Fact]
    public async Task CFG_U_057_Import_on_the_same_site_keeps_ids_and_updates_existing_objects()
    {
        var h = Fixture();
        var bundle = (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(10)), Alice, _ct)).ShouldBeSuccess();

        // Since the export: Building A was renamed live (v2) and Reader 1 deleted; the bundle's Campus was edited.
        h.Source.Put(Location, Id(11), 2, LocationJson("Building A (new wing)", 10));
        h.Source.Documents.Remove(Ref(Device, 51));
        bundle = bundle with
        {
            Objects = [.. bundle.Objects.Select(o => o.Id == Id(10) ? o with { Content = Doc(LocationJson("Campus North")) } : o)],
        };

        var report = (await h.ImportExport.ImportAsync(bundle, new ImportRequest(ImportMode.SameSite), Alice, _ct)).ShouldBeSuccess();

        report.Items.ShouldAllBe(i => i.Source == i.Target);
        var draft = (await h.Drafts.GetAsync(report.Draft!.Value, Alice, _ct)).ShouldBeSuccess();
        draft.Entries.OrderBy(e => e.Ref.Id).Select(e => (e.Ref, e.Operation, e.BaseVersion)).ShouldBe([
            (Ref(Location, 10), EntryOperation.Update, 1L),
            (Ref(Location, 11), EntryOperation.Update, 2L),
            (Ref(Device, 51), EntryOperation.Create, (long?)null),
        ]);
        Text(draft.Entries.Single(e => e.Ref.Id == Id(10)).Content!.Value, "/name/default").ShouldBe("Campus North");
        report.Items.Single(i => i.Source.Id == Id(11)).Conflict.ShouldBeTrue();
        report.Items.Single(i => i.Source.Id == Id(10)).Conflict.ShouldBeFalse();
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_058_Import_on_another_site_gives_new_ids_and_remaps_references()
    {
        var source = Fixture();
        var bundle = (await source.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(11), IncludeDependencies: false), Alice, _ct)).ShouldBeSuccess();
        Refs(bundle).ShouldBe([Ref(Location, 11), Ref(Server, 20), Ref(Device, 50), Ref(Device, 51), Ref(Link, 60)]);
        var target = new ConfigHarness();
        target.Source.Put(Location, Id(900), 1, LocationJson("Target campus"));
        target.Source.Put(Connection, Id(940), 1, """{"name":{"default":"Target panel"},"package":"acme.panel"}""");
        target.Source.Put(Device, Id(952), 1, DeviceJson("Target door", 920, 900));
        target.Source.Put(Tag, Id(931), 1, $$"""{"key":"urgent","name":{"default":"Urgent"},"familyId":"{{Id(930)}}"}""");

        // References to objects neither in the bundle nor on the target are reported, with where they are.
        var dry = (await target.ImportExport.ImportAsync(bundle, new ImportRequest(ImportMode.OtherSite, DryRun: true), Alice, _ct)).ShouldBeSuccess();
        dry.Draft.ShouldBeNull();
        dry.Creates.ShouldBe(5);
        dry.Items.ShouldAllBe(i => i.Action == ImportAction.Create && i.Target.Id != i.Source.Id && i.Target.Type == i.Source.Type);
        dry.UnmappedReferences.Select(p => ((string)p.Args["type"]!, (Guid)p.Args["id"]!, p.Path)).OrderBy(x => x.Item1).ShouldBe([
            (Connection, Id(40), "/connectionId"), (Device, Id(52), "/to"), (Location, Id(10), "/parentId"), (Tag, Id(31), "/tags/0"),
        ]);
        dry.UnmappedReferences.ShouldAllBe(p => p.Code == "config.import.unmapped_reference");

        // The user maps them; references between bundle objects follow the new ids.
        var report = (await target.ImportExport.ImportAsync(
            bundle, new ImportRequest(ImportMode.OtherSite, Mapping: new Dictionary<Guid, Guid> { [Id(10)] = Id(900), [Id(40)] = Id(940), [Id(52)] = Id(952), [Id(31)] = Id(931) }), Alice, _ct)).ShouldBeSuccess();
        report.UnmappedReferences.ShouldBeEmpty();
        Guid New(long n) => report.Items.Single(i => i.Source.Id == Id(n)).Target.Id;
        var draft = (await target.Drafts.GetAsync(report.Draft!.Value, Alice, _ct)).ShouldBeSuccess();
        JsonElement Content(long n) => draft.Entries.Single(e => e.Ref.Id == New(n)).Content!.Value;
        Text(Content(11), "/parentId").ShouldBe(Id(900).ToString());
        Text(Content(20), "/locationId").ShouldBe(New(11).ToString());
        Text(Content(20), "/connectionId").ShouldBe(Id(940).ToString());
        Text(Content(50), "/serverId").ShouldBe(New(20).ToString());
        Text(Content(51), "/parentId").ShouldBe(New(50).ToString());
        Text(Content(60), "/from").ShouldBe(New(50).ToString());
        Text(Content(60), "/to").ShouldBe(Id(952).ToString());
        Text(Content(50), "/tags/0").ShouldBe(Id(931).ToString());
        draft.Entries.ShouldAllBe(e => e.Operation == EntryOperation.Create);
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_059_Tags_calendars_and_other_keyed_objects_are_matched_by_key_on_another_site()
    {
        var source = Fixture();
        var bundle = (await source.ImportExport.ExportAsync(new ExportRequest(Objects: [Ref(Device, 50), Ref(Tag, 32)]), Alice, _ct)).ShouldBeSuccess();
        Refs(bundle).ShouldBe([Ref(Family, 30), Ref(Tag, 31), Ref(Tag, 32), Ref(Device, 50)]);
        var target = new ConfigHarness();
        target.Source.Put(Location, Id(900), 1, LocationJson("Target campus"));
        target.Source.Put(Server, Id(920), 1, ServerJson(900, 940));
        target.Source.Put(Connection, Id(940), 1, """{"name":{"default":"Target panel"},"package":"acme.panel"}""");
        target.Source.Put(Family, Id(930), 1, """{"key":"status","name":{"default":"État"}}""");
        target.Source.Put(Tag, Id(931), 1, $$"""{"key":"critical","name":{"default":"Critique"},"familyId":"{{Id(930)}}"}""");

        // Without a mapping for the server and the location, they are reported.
        var dry = (await target.ImportExport.ImportAsync(bundle, new ImportRequest(ImportMode.OtherSite, DryRun: true), Alice, _ct)).ShouldBeSuccess();
        dry.UnmappedReferences.Select(p => (string)p.Args["type"]!).Order(StringComparer.Ordinal).ShouldBe([Location, Server]);

        var report = (await target.ImportExport.ImportAsync(
            bundle, new ImportRequest(ImportMode.OtherSite, Mapping: new Dictionary<Guid, Guid> { [Id(20)] = Id(920), [Id(11)] = Id(900) }), Alice, _ct)).ShouldBeSuccess();

        // "status" and "critical" exist on the target: mapped, not imported; "spare" is new and goes into the matched family.
        report.Matched.ShouldBe(2);
        report.Creates.ShouldBe(2);
        report.Items.Single(i => i.Source.Id == Id(30)).ShouldBe(new ImportItem(Ref(Family, 30), Ref(Family, 930), ImportAction.Matched, false));
        report.Items.Single(i => i.Source.Id == Id(31)).ShouldBe(new ImportItem(Ref(Tag, 31), Ref(Tag, 931), ImportAction.Matched, false));
        report.UnmappedReferences.ShouldBeEmpty();
        var draft = (await target.Drafts.GetAsync(report.Draft!.Value, Alice, _ct)).ShouldBeSuccess();
        draft.Entries.Select(e => e.Ref.Type).Order(StringComparer.Ordinal).ShouldBe([Device, Tag]);
        var spare = draft.Entries.Single(e => e.Ref.Type == Tag).Content!.Value;
        Text(spare, "/familyId").ShouldBe(Id(930).ToString());
        var device = draft.Entries.Single(e => e.Ref.Type == Device).Content!.Value;
        Text(device, "/tags/0").ShouldBe(Id(931).ToString());
        Text(device, "/serverId").ShouldBe(Id(920).ToString());
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_060_A_dry_run_reports_creates_updates_conflicts_and_creates_no_draft()
    {
        var h = Fixture();
        var bundle = (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(10)), Alice, _ct)).ShouldBeSuccess();
        h.Source.Put(Location, Id(11), 2, LocationJson("Building A (new wing)", 10));
        h.Source.Documents.Remove(Ref(Device, 51));
        bundle = bundle with { Objects = [.. bundle.Objects.Select(o => o.Id == Id(10) ? o with { Content = Doc(LocationJson("Campus North")) } : o)] };

        var report = (await h.ImportExport.ImportAsync(bundle, new ImportRequest(ImportMode.SameSite, DryRun: true), Alice, _ct)).ShouldBeSuccess();

        (report.Creates, report.Updates, report.Unchanged, report.Matched, report.Conflicts).ShouldBe((1, 2, 5, 0, 1));
        report.Items.Count.ShouldBe(8);
        report.UnmappedReferences.ShouldBeEmpty();
        report.Secrets.ShouldBeEmpty();
        report.Draft.ShouldBeNull();
        (await h.Drafts.ListAsync(Alice, mine: true, _ct)).ShouldBeEmpty();

        // Without the edit permission of a type in the bundle nothing is imported.
        h.Authorizer.Denied.Add((Alice, "config.registry.edit"));
        (await h.ImportExport.ImportAsync(bundle, new ImportRequest(ImportMode.SameSite, DryRun: true), Alice, _ct)).ShouldFailWith("common.forbidden");

        // Bundles with an unknown type or the same object twice are refused.
        var unknown = bundle with { Objects = [new BundleObject("registry.nothing", Id(1), 1, Doc("{}"))] };
        (await h.ImportExport.ImportAsync(unknown, new ImportRequest(ImportMode.SameSite), Bob, _ct)).ShouldFailWith("config.import.invalid_bundle").Args["reason"].ShouldBe("unknown_type");
        var twice = bundle with { Objects = [bundle.Objects[0], bundle.Objects[0]] };
        (await h.ImportExport.ImportAsync(twice, new ImportRequest(ImportMode.SameSite), Bob, _ct)).ShouldFailWith("config.import.invalid_bundle").Args["reason"].ShouldBe("duplicate");
    }

    [Fact]
    public async Task CFG_U_061_Tabular_export_has_localised_headers_and_a_row_of_field_keys()
    {
        var h = Fixture();

        var csv = (await h.ImportExport.ExportTableAsync(Device, TableFormat.Csv, "fr", Alice, _ct)).ShouldBeSuccess();

        csv.AsSpan(0, 3).ToArray().ShouldBe(new byte[] { 0xEF, 0xBB, 0xBF });
        var rows = TableFiles.ReadCsv(csv);
        rows[0].ShouldBe(["Identifiant", "Nom", "Type d'équipement", "Serveur", "Emplacement", "Équipement parent", "Étiquettes", "Activé", "Maintenance"]);
        rows[1].ShouldBe(["id", "/name/default", "/type", "/serverId", "/locationId", "/parentId", "/tags", "/enabled", "/maintenance"]);
        rows.Skip(2).Select(r => r[0]).ShouldBe([Id(50).ToString(), Id(51).ToString(), Id(52).ToString()]);
        rows[2].ShouldBe([Id(50).ToString(), "Door 1", "ac.door@1.0.0", Id(20).ToString(), Id(11).ToString(), string.Empty, Id(31).ToString(), "true", string.Empty]);
        TableFiles.ReadCsv((await h.ImportExport.ExportTableAsync(Device, TableFormat.Csv, "ar", Alice, _ct)).ShouldBeSuccess())[0][1].ShouldBe("الاسم");
        TableFiles.ReadCsv((await h.ImportExport.ExportTableAsync(Device, TableFormat.Csv, "en", Alice, _ct)).ShouldBeSuccess())[0][1].ShouldBe("Name");

        // In XLSX the key row is hidden.
        using (var workbook = new XLWorkbook(new MemoryStream((await h.ImportExport.ExportTableAsync(Device, TableFormat.Xlsx, "en", Alice, _ct)).ShouldBeSuccess())))
        {
            var sheet = workbook.Worksheets.First();
            sheet.Cell(1, 2).GetString().ShouldBe("Name");
            sheet.Cell(2, 2).GetString().ShouldBe("/name/default");
            sheet.Row(2).IsHidden.ShouldBeTrue();
            sheet.Cell(3, 1).GetString().ShouldBe(Id(50).ToString());
        }

        // Locations, tags and users are tabular too; servers are not.
        foreach (var type in new[] { Location, Tag, "identity.user" })
        {
            (await h.ImportExport.ExportTableAsync(type, TableFormat.Csv, "en", Alice, _ct)).ShouldBeSuccess();
        }

        (await h.ImportExport.ExportTableAsync(Server, TableFormat.Csv, "en", Alice, _ct)).ShouldFailWith("config.import.invalid_table").Args["reason"].ShouldBe("not_tabular");
        h.Authorizer.Denied.Add((Bob, "config.registry.view"));
        (await h.ImportExport.ExportTableAsync(Device, TableFormat.Csv, "en", Bob, _ct)).ShouldFailWith("common.forbidden");
    }

    private static byte[] Csv(params string[] lines) => Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n");

    [Fact]
    public async Task CFG_U_062_Tabular_import_reports_problems_by_row_number()
    {
        var h = Fixture();
        const string Keys = "id,/name/default,/type,/serverId,/locationId,/enabled";
        string Row(string id, string name, string server, string enabled) => $"{id},{name},ac.door@1.0.0,{server},{Id(11)},{enabled}";
        var file = Csv(
            "Id,Name,Type,Server,Location,Enabled",
            Keys,
            Row(Id(50).ToString(), "Door 1 renamed", Id(20).ToString(), "true"),
            Row(string.Empty, "New door", Id(20).ToString(), "maybe"),
            Row("not-a-uuid", "Bad id", Id(20).ToString(), "true"),
            Row(string.Empty, "Orphan", string.Empty, "true"),
            Row(string.Empty, "Ghost", Id(99).ToString(), string.Empty));

        var result = (await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, file, dryRun: false, Alice, _ct)).ShouldBeSuccess();

        result.Rows.ShouldBe(5);
        result.Draft.ShouldBeNull();
        result.Problems.Select(p => (p.Row, p.Problem.Code, p.Problem.Path)).ShouldBe([
            (4, "common.value.invalid_format", "/enabled"),
            (5, "common.value.invalid_format", "/id"),
            (6, "common.value.required", "/serverId"),
            (7, "config.reference.missing", null),
        ]);
        result.Problems[0].Problem.Args["expected"].ShouldBe("boolean");
        (await h.Drafts.ListAsync(Alice, mine: true, _ct)).ShouldBeEmpty();

        // Once every cell can be read, the draft is created with the problems the rows still have.
        var readable = Csv("Id,Name", Keys, Row(Id(50).ToString(), "Door 1 renamed", Id(20).ToString(), "true"), Row(string.Empty, "Ghost", Id(99).ToString(), string.Empty));
        var second = (await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, readable, dryRun: false, Alice, _ct)).ShouldBeSuccess();
        (second.Creates, second.Updates).ShouldBe((1, 1));
        second.Problems.ShouldHaveSingleItem().Row.ShouldBe(4);
        var draft = (await h.Drafts.GetAsync(second.Draft!.Value, Alice, _ct)).ShouldBeSuccess();
        draft.Entries.Count.ShouldBe(2);
        draft.Problems.ShouldContain(p => p.Code == "config.reference.missing");
        var updated = draft.Entries.Single(e => e.Ref == Ref(Device, 50));
        updated.BaseVersion.ShouldBe(4);
        Text(updated.Content!.Value, "/name/default").ShouldBe("Door 1 renamed");
        Text(updated.Content!.Value, "/tags/0").ShouldBe(Id(31).ToString());   // no column: kept from the live document

        // Files without the key row or with an unknown key are refused.
        (await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, Csv("Name", "Door"), false, Alice, _ct)).ShouldFailWith("config.import.invalid_table").Args["reason"].ShouldBe("no_key_row");
        (await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, Csv("id,/colour", "x,y"), false, Alice, _ct)).ShouldFailWith("config.import.invalid_table").Args["reason"].ShouldBe("unknown_column");
        (await h.ImportExport.ImportTableAsync(Device, TableFormat.Xlsx, Csv("id"), false, Alice, _ct)).ShouldFailWith("config.import.invalid_table").Args["reason"].ShouldBe("unreadable");
    }

    [Fact]
    public async Task CFG_U_063_Csv_detects_the_delimiter_and_skips_the_byte_order_mark()
    {
        byte[] Bom(string text) => [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)];
        string[][] expected = [["a", "b", "c;d,e"], ["1", "x\"y", string.Empty], ["line\nbreak", "2", "3"]];

        TableFiles.ReadCsv(Bom("a;b;\"c;d,e\"\r\n1;\"x\"\"y\";\r\n\"line\nbreak\";2;3\r\n")).ShouldBe(expected);
        TableFiles.ReadCsv(Encoding.UTF8.GetBytes("a,b,\"c;d,e\"\n1,\"x\"\"y\",\n\"line\nbreak\",2,3")).ShouldBe(expected);
        TableFiles.DetectDelimiter("\"a;b;c\",d,e\n").ShouldBe(',');
        TableFiles.DetectDelimiter("a;b,c;d\n").ShouldBe(';');

        // What we write reads back the same; a semicolon file with a BOM (Excel, French settings) imports.
        IReadOnlyList<string>[] rows = [["id", "name"], ["1", "a;b,\"c\""], [" lead", string.Empty]];
        TableFiles.ReadCsv(TableFiles.WriteCsv(rows, ';')).ShouldBe(rows.Select(r => r.ToArray()).ToList());
        TableFiles.ReadCsv(TableFiles.WriteCsv(rows, ',')).ShouldBe(rows.Select(r => r.ToArray()).ToList());

        var h = Fixture();
        var file = Bom($"Identifiant;Nom\r\nid;/name/default\r\n{Id(50)};\"Porte 1; entrée\"\r\n");
        var result = (await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, file, dryRun: false, Alice, _ct)).ShouldBeSuccess();
        result.Updates.ShouldBe(1);
        var draft = (await h.Drafts.GetAsync(result.Draft!.Value, Alice, _ct)).ShouldBeSuccess();
        Text(draft.Entries.ShouldHaveSingleItem().Content!.Value, "/name/default").ShouldBe("Porte 1; entrée");
    }

    [Fact]
    public async Task CFG_U_064_Xlsx_round_trips()
    {
        var h = Fixture();
        var file = (await h.ImportExport.ExportTableAsync(Device, TableFormat.Xlsx, "fr", Alice, _ct)).ShouldBeSuccess();

        // Unchanged: nothing to do.
        var same = (await h.ImportExport.ImportTableAsync(Device, TableFormat.Xlsx, file, dryRun: true, Alice, _ct)).ShouldBeSuccess();
        (same.Rows, same.Creates, same.Updates).ShouldBe((3, 0, 0));
        same.Problems.ShouldBeEmpty();

        // Edited in Excel: a renamed device, maintenance typed as an Excel boolean, a new row without id.
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var sheet = workbook.Worksheets.First();
        sheet.Cell(3, 2).Value = "Door 1 (lobby)";
        sheet.Cell(3, 9).Value = true;
        sheet.Cell(6, 2).Value = "Door 3";
        sheet.Cell(6, 3).Value = "ac.door@1.0.0";
        sheet.Cell(6, 4).Value = Id(20).ToString();
        sheet.Cell(6, 5).Value = Id(12).ToString();
        using var edited = new MemoryStream();
        workbook.SaveAs(edited);

        var result = (await h.ImportExport.ImportTableAsync(Device, TableFormat.Xlsx, edited.ToArray(), dryRun: false, Alice, _ct)).ShouldBeSuccess();

        (result.Rows, result.Creates, result.Updates).ShouldBe((4, 1, 1));
        result.Problems.ShouldBeEmpty();
        var draft = (await h.Drafts.GetAsync(result.Draft!.Value, Alice, _ct)).ShouldBeSuccess();
        var door = draft.Entries.Single(e => e.Ref == Ref(Device, 50)).Content!.Value;
        Text(door, "/name/default").ShouldBe("Door 1 (lobby)");
        door.GetProperty("maintenance").GetBoolean().ShouldBeTrue();
        door.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        Text(door, "/tags/0").ShouldBe(Id(31).ToString());
        Text(draft.Entries.Single(e => e.Operation == EntryOperation.Create).Content!.Value, "/locationId").ShouldBe(Id(12).ToString());
    }

    [Fact]
    public async Task CFG_U_065_Imports_create_a_draft_and_change_nothing_live_until_it_is_published()
    {
        var h = Fixture();
        var before = h.Source.Documents.ToDictionary(d => d.Key, d => (d.Value.Version, d.Value.Content.GetRawText()));
        var bundle = (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(10)), Alice, _ct)).ShouldBeSuccess();
        bundle = bundle with { Objects = [.. bundle.Objects.Select(o => o.Id == Id(10) ? o with { Content = Doc(LocationJson("Campus North")) } : o)] };

        var report = (await h.ImportExport.ImportAsync(bundle, new ImportRequest(ImportMode.SameSite, DraftName: Kernel.Text.LocalizedName.Of("Restore campus")), Alice, _ct)).ShouldBeSuccess();
        var table = (await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, Csv("id,/name/default", $"{Id(52)},Door 2 renamed"), false, Alice, _ct)).ShouldBeSuccess();

        var drafts = await h.Drafts.ListAsync(Alice, mine: true, _ct);
        drafts.Select(d => d.Id).Order().ShouldBe(new[] { report.Draft!.Value, table.Draft!.Value }.Order());
        drafts.ShouldAllBe(d => d.Status == DraftStatus.Open && d.Owner == Alice && d.Entries.Count == 1);
        drafts.Single(d => d.Id == report.Draft).Name.Default.ShouldBe("Restore campus");
        h.Source.Documents.ToDictionary(d => d.Key, d => (d.Value.Version, d.Value.Content.GetRawText())).ShouldBe(before);
        h.Publisher.Published.ShouldBeEmpty();
    }

    /// <summary>A site with one location and server and <paramref name="count"/> devices.</summary>
    private static ConfigHarness Large(int count)
    {
        var h = new ConfigHarness();
        h.Source.Put(Location, Id(11), 1, LocationJson("Building A"));
        h.Source.Put(Server, Id(20), 1, ServerJson(11));
        h.Source.Put(Connection, Id(40), 1, """{"name":{"default":"Panel"},"package":"acme.panel"}""");
        for (var i = 0; i < count; i++)
        {
            h.Source.Put(Device, Id(100_000 + i), 1, DeviceJson($"Device {i}", 20, 11));
        }

        return h;
    }

    private static ConfigHarness Target()
    {
        var target = new ConfigHarness();
        target.Source.Put(Location, Id(900), 1, LocationJson("Target"));
        target.Source.Put(Server, Id(920), 1, ServerJson(900, 940));
        target.Source.Put(Connection, Id(940), 1, """{"name":{"default":"Panel"},"package":"acme.panel"}""");
        return target;
    }

    private const int LargeCount = 10_000;

    [Fact]
    public async Task CFG_U_066_Importing_10000_devices_creates_the_draft_within_30_seconds()
    {
        var bundle = (await Large(LargeCount).ImportExport.ExportAsync(new ExportRequest(Types: [Device]), Alice, _ct)).ShouldBeSuccess();
        var target = Target();

        var clock = Stopwatch.StartNew();
        var report = (await target.ImportExport.ImportAsync(
            bundle, new ImportRequest(ImportMode.OtherSite, Mapping: new Dictionary<Guid, Guid> { [Id(11)] = Id(900), [Id(20)] = Id(920) }), Alice, _ct)).ShouldBeSuccess();
        clock.Stop();

        report.Creates.ShouldBe(LargeCount);
        report.UnmappedReferences.ShouldBeEmpty();
        (await target.Drafts.GetAsync(report.Draft!.Value, Alice, _ct)).ShouldBeSuccess().Entries.Count.ShouldBe(LargeCount);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task CFG_U_067_The_validation_job_of_a_10000_device_import_finishes_within_60_seconds()
    {
        var bundle = (await Large(LargeCount).ImportExport.ExportAsync(new ExportRequest(Types: [Device]), Alice, _ct)).ShouldBeSuccess();
        var target = Target();
        var report = (await target.ImportExport.ImportAsync(
            bundle, new ImportRequest(ImportMode.OtherSite, Mapping: new Dictionary<Guid, Guid> { [Id(11)] = Id(900), [Id(20)] = Id(920) }), Alice, _ct)).ShouldBeSuccess();

        var clock = Stopwatch.StartNew();
        var job = target.Drafts.StartValidation(report.Draft!.Value, Alice, _ct);
        var draft = (await job.Completion).Value;
        clock.Stop();

        job.Total.ShouldBe(LargeCount);
        job.Done.ShouldBe(LargeCount);
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60));
    }

    private static List<IReadOnlyList<string>> NewDeviceRows(int count)
    {
        List<IReadOnlyList<string>> rows = [["Id", "Name", "Type", "Server", "Location"], ["id", "/name/default", "/type", "/serverId", "/locationId"]];
        for (var i = 0; i < count; i++)
        {
            rows.Add([string.Empty, $"New device {i}", "ac.door@1.0.0", Id(20).ToString(), Id(11).ToString()]);
        }

        return rows;
    }

    [Fact]
    public async Task CFG_U_068_A_csv_import_of_10000_devices_finishes_within_30_seconds()
    {
        var h = Large(0);
        var file = TableFiles.WriteCsv(NewDeviceRows(LargeCount), ';');

        var clock = Stopwatch.StartNew();
        var result = (await h.ImportExport.ImportTableAsync(Device, TableFormat.Csv, file, dryRun: false, Alice, _ct)).ShouldBeSuccess();
        clock.Stop();

        (result.Rows, result.Creates).ShouldBe((LargeCount, LargeCount));
        result.Problems.ShouldBeEmpty();
        (await h.Drafts.GetAsync(result.Draft!.Value, Alice, _ct)).ShouldBeSuccess().Entries.Count.ShouldBe(LargeCount);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task CFG_U_069_An_xlsx_import_of_10000_devices_finishes_within_30_seconds()
    {
        var h = Large(0);
        var file = TableFiles.Write(TableFormat.Xlsx, Device, NewDeviceRows(LargeCount), TabularImporter.KeyRow);

        var clock = Stopwatch.StartNew();
        var result = (await h.ImportExport.ImportTableAsync(Device, TableFormat.Xlsx, file, dryRun: false, Alice, _ct)).ShouldBeSuccess();
        clock.Stop();

        (result.Rows, result.Creates).ShouldBe((LargeCount, LargeCount));
        result.Problems.ShouldBeEmpty();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task CFG_U_070_Exporting_10000_devices_finishes_within_30_seconds()
    {
        var h = Large(LargeCount);

        var clock = Stopwatch.StartNew();
        var bundle = (await h.ImportExport.ExportAsync(new ExportRequest(UnderLocation: Id(11)), Alice, _ct)).ShouldBeSuccess();
        var json = ConfigBundleJson.Write(bundle);
        var xlsx = (await h.ImportExport.ExportTableAsync(Device, TableFormat.Xlsx, "en", Alice, _ct)).ShouldBeSuccess();
        clock.Stop();

        bundle.Objects.Count(o => o.Type == Device).ShouldBe(LargeCount);
        ConfigBundleJson.Parse(json).Value.Objects.Count.ShouldBe(LargeCount + 2);
        xlsx.Length.ShouldBeGreaterThan(0);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }
}
