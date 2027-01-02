using System.Data.Common;
using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Xunit;
using ImportRequest = Watchpoint.Registry.Contracts.ImportRequest;

namespace Watchpoint.Configuration.Tests;

/// <summary>Discovered devices in drafts (spec CFG §4 and §6.1; T3.02i).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class DiscoveredDeviceTests
{
    private const string View = "config.integrations.view";
    private const string Edit = "config.registry.edit";
    private static readonly ConnectionId _connection = ConnectionId.From(ConfigHarness.Id(70));
    private static readonly ServerId _server = ServerId.From(ConfigHarness.Id(90));
    private static readonly LocationId _serverRoom = LocationId.From(ConfigHarness.Id(91)), _hall = LocationId.From(ConfigHarness.Id(92));
    private static readonly TypeRef _door = Type("ac.door", "1.0.0");
    private readonly DoorRegistry _registry = new();
    private readonly Discovered _discovered = new();
    private readonly ConfigHarness _config;
    private readonly DiscoveredToDraft _add;

    public DiscoveredDeviceTests()
    {
        _registry.Servers = [new Server(_server, Type("generic.server", "1.0.0"), _connection, null, "srv", null, "Server", _serverRoom, [], new Dictionary<string, WpValue>(), true, false, 1)];
        var documents = new FakeSource();
        documents.Put("registry.server", _server.Value, 1, "{}");
        documents.Put("registry.location", _serverRoom.Value, 1, "{}");
        documents.Put("registry.location", _hall.Value, 1, "{}");
        DiscoveredDeviceRules? rules = null;
        _config = new ConfigHarness(null, false, [.. ModuleObjectTypes.All.Select(d => new DocumentObjectType(
            d.Type == "registry.device" ? d with { Rule = (e, v, ct) => rules!.ValidateAsync(e, v, ct) } : d, documents))]);
        rules = new DiscoveredDeviceRules(_registry, _discovered, new Catalog(), _config.Authorizer);
        _add = new DiscoveredToDraft(_config.Drafts, rules, _registry, _config.Types, _config.Authorizer);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TypeRef Type(string id, string version) => new(TypeId.FromTrusted(id), SemVersion.Parse(version).Value);

    private static Device Door(string native, LocationId at) => new(DeviceId.New(), _door, _server, null, native, null, native, at, [], new Dictionary<string, WpValue>(),
        new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 1);

    private void Report(string native, string? parent = null, DiscoveredStatus status = DiscoveredStatus.New, TypeRef? type = null, string server = "srv") => _discovered.Items[new(_connection, native)] =
        new DiscoveredItem(_connection, native, "device", server, parent, type ?? _door, "Vendor " + native, new Dictionary<string, WpValue> { ["ip"] = WpValue.String("10.0.0.1") }, status, default, default);

    private static string Document(string native, string more = "", string type = "ac.door@1.0.0", Guid? server = null) =>
        $$"""{"type":"{{type}}","serverId":"{{server ?? _server.Value}}","connectionId":"{{_connection.Value}}","nativeId":"{{native}}","locationId":"{{_hall.Value}}"{{more}}}""";

    [Fact]
    public async Task CFG_U_179_The_entries_of_an_import_are_gone_through_once_for_all_its_devices()
    {
        var entries = Enumerable.Range(0, 20).Select(i =>
        {
            Report($"n{i}");
            return new DraftEntry(Guid.NewGuid(), new ConfigObjectRef("registry.device", Guid.NewGuid()), EntryOperation.Create, null, JsonDocument.Parse(Document($"n{i}")).RootElement, default);
        }).ToList();
        var view = new CountedView(entries);
        var rules = new DiscoveredDeviceRules(_registry, _discovered, new Catalog(), _config.Authorizer);
        (await rules.ValidateAsync(entries[0], view, Ct)).ShouldBeEmpty();
        var once = view.Read;

        foreach (var entry in entries.Skip(1))
        {
            (await rules.ValidateAsync(entry, view, Ct)).ShouldBeEmpty();
        }

        view.Read.ShouldBe(once);
    }

    [Fact]
    public void CFG_U_189_The_place_a_system_suggests_is_no_attribute_of_the_device_a_draft_imports()
    {
        Report("n1");
        var key = new DiscoveredKey(_connection, "n1");
        var item = _discovered.Items[key];
        _discovered.Items[key] = item with { VendorAttributes = new Dictionary<string, WpValue>(item.VendorAttributes) { ["suggestedLocation"] = WpValue.String("Server room") } };
        var entry = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef("registry.device", Guid.NewGuid()), EntryOperation.Create, null, JsonDocument.Parse(Document("n1")).RootElement, default);

        var device = new DiscoveredImport(_registry, _discovered.Items, [entry]).DeviceOf(entry, new Dictionary<CustomFieldId, CustomFieldDefinition>()).Value;

        device.Attributes.Keys.ShouldBe(["ip"]);
        device.LocationId.ShouldBe(_hall);
    }

    private sealed class CountedView(IReadOnlyCollection<DraftEntry> entries) : IDraftView
    {
        public int Read { get; private set; }

        public UserId? Actor => ConfigHarness.Alice;

        public IReadOnlyCollection<DraftEntry> Entries
        {
            get
            {
                Read++;
                return entries;
            }
        }

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>The problems of a device that a draft of <paramref name="actor"/> creates with a document.</summary>
    private async Task<string[]> CheckAsync(string document, UserId? actor = null)
    {
        var draft = await _config.NewDraftAsync(actor);
        draft = await _config.SetAsync(draft, "registry.device", 1, EntryOperation.Create, document, actor: actor);
        return [.. draft.Problems.Select(p => p.Code + (p.Args.TryGetValue("field", out var field) ? " " + field : ""))];
    }

    private async Task<DiscoveredAdded> AddAsync(Draft draft, string[] natives, Dictionary<string, ImportOverrides>? overrides = null, LocationId? place = null, UserId? actor = null)
    {
        var result = await _add.AddAsync(draft.Id, actor ?? draft.Owner, draft.Version, _connection, new ImportRequest(natives, overrides, place), Ct);
        return result.Value;
    }

    private static string Refusals(DiscoveredAdded added) => string.Join(" ", added.Refused.Select(r => r.NativeId + ":" + r.Reason.Code.Value));

    private static string? Member(DraftEntry entry, string name) => entry.Content!.Value.TryGetProperty(name, out var value) ? value.GetString() : null;

    [Fact]
    public async Task CFG_U_132_A_draft_creates_a_device_only_from_a_discovered_one()
    {
        Report("d1");
        Report("child", parent: "d1");
        Report("off", status: DiscoveredStatus.Ignored);
        Report("odd", type: Type("vendor.unknown", "1.0.0"));
        Report("lost", server: "srv-9");
        Report("there");
        _registry.Devices = [Door("there", _hall)];

        (await CheckAsync(Document("d1"))).ShouldBeEmpty();
        (await CheckAsync(Document("d1", type: "ac.door@1.4.0"))).ShouldBeEmpty("another minor version is the same type");
        (await CheckAsync(Document("invented"))).ShouldBe(["registry.discovered.not_found"]);
        (await CheckAsync(Document("off"))).ShouldBe(["registry.discovered.ignored"]);
        (await CheckAsync(Document("there"))).ShouldBe(["registry.device.duplicate_native_id"]);
        (await CheckAsync(Document("lost"))).ShouldBe(["registry.server.not_found"]);
        (await CheckAsync(Document("odd", type: "vendor.unknown@1.0.0"))).ShouldBe(["model.type.not_found"]);
        (await CheckAsync(Document("child"))).ShouldBe(["registry.discovered.parent_missing"]);

        // The document cannot say something else than the discovered device.
        (await CheckAsync(Document("d1", type: "ac.reader@1.0.0"))).ShouldBe(["registry.discovered.changed type"]);
        (await CheckAsync(Document("d1", type: "ac.door@2.0.0"))).ShouldBe(["registry.discovered.changed type"]);
        (await CheckAsync(Document("d1", server: Guid.NewGuid()))).ShouldContain("registry.discovered.changed serverId");
        (await CheckAsync(Document("d1", $$""","parentId":"{{Guid.NewGuid()}}" """))).ShouldContain("registry.discovered.changed parentId");

        // The document of a device that was, or of no discovered device at all.
        (await CheckAsync(Document("d1", ""","attributes":{}"""))).ShouldBe(["config.publish.not_supported"]);
        (await CheckAsync($$"""{"type":"ac.door@1.0.0","serverId":"{{_server.Value}}","locationId":"{{_hall.Value}}"}""")).ShouldBe(["config.publish.not_supported"]);
        var view = new Rollback([new DraftEntry(Guid.NewGuid(), new("registry.device", Guid.NewGuid()), EntryOperation.Create, null, JsonDocument.Parse(Document("d1")).RootElement, default)]);
        (await _config.Types.Find("registry.device")!.ValidateAsync(view.Entries.First(), view, Ct)).Single().Code.ShouldBe("config.publish.not_supported");

        // Whoever may not see the connection learns nothing about what is there.
        _config.Authorizer.Denied.Add((ConfigHarness.Bob, View));
        (await CheckAsync(Document("d1"), ConfigHarness.Bob)).ShouldBe(["registry.discovered.not_found"]);
        (await CheckAsync(Document("there"), ConfigHarness.Bob)).ShouldBe(["registry.discovered.not_found"]);
    }

    [Fact]
    public async Task CFG_U_133_Discovered_devices_go_into_a_draft_and_each_refusal_has_its_reason()
    {
        Report("a-reader", parent: "z-door");
        Report("z-door");
        Report("orphan", parent: "not-asked");
        Report("not-asked");
        Report("off", status: DiscoveredStatus.Ignored);
        Report("sub", parent: "there");
        Report("there");
        _registry.Devices = [Door("there", _hall)];
        var tag = TagId.New();

        var added = await AddAsync(await _config.NewDraftAsync(), ["a-reader", "z-door", "orphan", "off", "sub", "there", "invented", "z-door"],
            new() { ["z-door"] = new ImportOverrides(LocalizedName.Of("Main door"), _hall, []), ["a-reader"] = new ImportOverrides(Tags: [tag]) });

        added.Added.ShouldBe(3);
        Refusals(added).ShouldBe("orphan:registry.discovered.parent_missing off:registry.discovered.ignored there:registry.device.duplicate_native_id invented:registry.discovered.not_found");
        var entries = added.Draft.Entries.ToDictionary(e => Member(e, "nativeId")!);
        entries.Keys.ShouldBe(["z-door", "a-reader", "sub"], ignoreOrder: true);
        entries.Values.ShouldAllBe(e => e.Operation == EntryOperation.Create && Member(e, "type") == "ac.door@1.0.0" && Member(e, "connectionId") == _connection.Value.ToString("D"));
        entries["z-door"].Content!.Value.GetProperty("name").GetProperty("default").GetString().ShouldBe("Main door");
        (Member(entries["a-reader"], "parentId"), Member(entries["a-reader"], "locationId")).ShouldBe((entries["z-door"].Ref.Id.ToString("D"), _hall.Value.ToString("D")), "it follows its parent");
        entries["a-reader"].Content!.Value.GetProperty("tags")[0].GetGuid().ShouldBe(tag.Value);
        (Member(entries["sub"], "parentId"), Member(entries["sub"], "locationId")).ShouldBe((_registry.Devices[0].Id.Value.ToString("D"), _hall.Value.ToString("D")));
        added.Draft.Problems.Select(p => p.Code).ShouldBe(["config.reference.missing", "config.reference.missing"], "only the tag and the device no document stands for here");

        // Once more: they are in it; a child finds its parent there. Without a place of its own a device goes where the request says, else to its server.
        Report("late", parent: "a-reader");
        Report("e");
        var more = await AddAsync(added.Draft, ["z-door", "late"]);
        (more.Added, Refusals(more)).ShouldBe((1, "z-door:registry.discovered.in_draft"));
        Member((await AddAsync(await _config.NewDraftAsync(), ["e"])).Draft.Entries.Single(), "locationId").ShouldBe(_serverRoom.Value.ToString("D"));
        Member((await AddAsync(await _config.NewDraftAsync(), ["e"], place: _hall)).Draft.Entries.Single(), "locationId").ShouldBe(_hall.Value.ToString("D"));

        // Nothing went in: the draft is as it was.
        var none = await AddAsync(more.Draft, ["z-door"]);
        (none.Added, none.Draft.Version).ShouldBe((0, more.Draft.Version));
    }

    [Fact]
    public async Task CFG_U_134_Adding_discovered_devices_needs_the_rights_an_open_draft_and_at_most_500()
    {
        for (var i = 0; i <= DiscoveredToDraft.MaxItems; i++)
        {
            Report("d" + i);
        }

        var draft = await _config.NewDraftAsync();
        async Task<string> RefusedAsync(string[] natives, long version, UserId? actor = null) =>
            (await _add.AddAsync(draft.Id, actor ?? ConfigHarness.Alice, version, _connection, new ImportRequest(natives), Ct)).Error.Code.Value;
        string[] all = [.. Enumerable.Range(0, DiscoveredToDraft.MaxItems + 1).Select(i => "d" + i)];
        (await RefusedAsync(all, draft.Version)).ShouldBe("common.validation.failed");
        (await RefusedAsync([], draft.Version)).ShouldBe("common.validation.failed");
        (await RefusedAsync(["d1"], draft.Version, ConfigHarness.Bob)).ShouldBe("config.draft.not_found");
        (await RefusedAsync(["d1"], draft.Version + 1)).ShouldBe("common.version.conflict");

        _config.Authorizer.Denied.Add((ConfigHarness.Alice, Edit));
        Refusals(await AddAsync(draft, ["d1"])).ShouldBe("d1:common.forbidden");
        _config.Authorizer.Denied.Add((ConfigHarness.Alice, View));
        Refusals(await AddAsync(draft, ["d1", "invented"])).ShouldBe("d1:registry.discovered.not_found invented:registry.discovered.not_found");
        _config.Authorizer.Denied.Clear();

        var full = await AddAsync(draft, all[..DiscoveredToDraft.MaxItems]);
        (full.Added, full.Refused.Count, full.Draft.Entries.Count, full.Draft.Problems.Count).ShouldBe((500, 0, 500, 0));
        (await _config.Drafts.RequestApprovalAsync(full.Draft, ConfigHarness.Alice, null, Ct)).IsSuccess.ShouldBeTrue();
        (await RefusedAsync(["d500"], full.Draft.Version + 1)).ShouldBe("config.draft.not_open");
    }

    [Fact]
    public void CFG_U_135_Connection_and_native_id_of_a_device_never_change_and_older_documents_stay_valid()
    {
        var device = Door("there", _hall);
        _registry.Devices = [device];
        var live = RegistryDocuments.Load(_registry, "registry.device", device.Id.Value)!;
        (live.Content.GetProperty("nativeId").GetString(), live.Content.GetProperty("connectionId").GetGuid()).ShouldBe(("there", _connection.Value));
        Result<RegistryChange> Change(string document) => RegistryDocuments.ToChange(_registry, new DraftEntry(Guid.NewGuid(), live.Ref, EntryOperation.Update, 1, JsonDocument.Parse(document).RootElement, default));

        Change(live.Content.GetRawText()).IsSuccess.ShouldBeTrue();
        Change($$"""{"type":"ac.door@1.0.0","serverId":"{{_server.Value}}","locationId":"{{_hall.Value}}"}""").IsSuccess.ShouldBeTrue("a document from before");
        Change(Document("other")).Error.Code.Value.ShouldBe(ConfigurationErrors.EntryInvalid);
        Change(Document("there").Replace(_connection.Value.ToString(), Guid.NewGuid().ToString(), StringComparison.Ordinal)).Error.Code.Value.ShouldBe(ConfigurationErrors.EntryInvalid);
    }

    private sealed class Rollback(IReadOnlyCollection<DraftEntry> entries) : IDraftView
    {
        public UserId? Actor => ConfigHarness.Alice;

        public bool IsRollback => true;

        public IReadOnlyCollection<DraftEntry> Entries => entries;

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Discovered : IDiscoveredDevices
    {
        public Dictionary<DiscoveredKey, DiscoveredItem> Items { get; } = [];

        public Task<IReadOnlyDictionary<DiscoveredKey, DiscoveredItem>> FindAsync(IReadOnlyCollection<DiscoveredKey> keys, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<DiscoveredKey, DiscoveredItem>>(Items.Where(i => keys.Contains(i.Key)).ToDictionary());

        public Task<IReadOnlyDictionary<DiscoveredKey, DiscoveredItem>> TakeAsync(IReadOnlyCollection<DiscoveredKey> keys, DbConnection connection, DbTransaction transaction, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}

/// <summary>A catalogue that knows every type but <c>vendor.unknown</c>.</summary>
internal sealed class Catalog : ITypeCatalog
{
    public long Revision => 1;

    public event EventHandler<CatalogChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public Result<DeviceTypeDefinition> Get(TypeRef type) => type.Id.ToString() == "vendor.unknown" ? Error.NotFound("model.type.not_found") : (DeviceTypeDefinition)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DeviceTypeDefinition));

    public Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) => throw new NotSupportedException();

    public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => throw new NotSupportedException();

    public Result<CapabilityDefinition> GetCapability(CapabilityId id, SemVersion version) => throw new NotSupportedException();

    public Task<Result<CatalogChange>> RegisterPackageAsync(PackageId package, SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UnregisterPackageAsync(PackageId package, SemVersion packageVersion, CancellationToken ct) => throw new NotSupportedException();
}
