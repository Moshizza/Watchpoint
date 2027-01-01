using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Xunit;

namespace Watchpoint.Configuration.Tests;

/// <summary>Custom fields and geometry in drafts (spec CFG §4, REG §6 step 9; T3.12c).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class RegistryFieldRulesTests
{
    private static readonly CustomFieldDefinition _owner = Field(1, "owner", CustomFieldKind.String);
    private static readonly CustomFieldDefinition _state = Field(2, "state", CustomFieldKind.Enum, "good", "bad");
    private readonly DoorRegistry _registry = new() { Fields = [_owner, _state] };

    private static CustomFieldDefinition Field(int n, string key, CustomFieldKind kind, params string[] options) =>
        new(CustomFieldId.From(Id(n)), CustomFieldTarget.Device, key, LocalizedName.Of(key), kind, false, options, 1);

    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    private static Device Door(int n, params (CustomFieldDefinition Field, WpValue Value)[] values) => new(
        DeviceId.From(Id(n)), new TypeRef(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), ServerId.From(Id(90)), null, "d" + n, null, "Door", LocationId.From(Id(91)), [],
        new Dictionary<string, WpValue>(), values.ToDictionary(v => v.Field.Id, v => v.Value), new HashSet<CapabilityId>(), null, true, false, false, default, 1);

    private static DraftEntry Entry(string type, int n, string? json, EntryOperation op = EntryOperation.Update) =>
        new(Guid.NewGuid(), new ConfigObjectRef(type, Id(n)), op, 1, json is null ? null : JsonDocument.Parse(json).RootElement, default);

    private static DraftEntry DeviceEntry(int n, string members) => Entry("registry.device", n, "{" + members + "}");

    private static DraftEntry FieldEntry(int n, string key, string valueType, string more = "", string target = "device") =>
        Entry("registry.customField", n, $$"""{"key":"{{key}}","name":{"default":"X"},"target":"{{target}}","valueType":"{{valueType}}"{{more}}}""");

    /// <summary>The problems of the first entry, in a draft with all of them.</summary>
    private async Task<string[]> CheckAsync(params DraftEntry[] entries) =>
        [.. (await new RegistryFieldRules(_registry).ValidateAsync(entries[0], new View(entries), TestContext.Current.CancellationToken))
            .Select(p => $"{(p.Severity == ProblemSeverity.Warning ? "(warning) " : "")}{p.Path} {p.Code}{(p.Args.TryGetValue("count", out var n) ? " " + n : "")}")];

    [Fact]
    public async Task CFG_U_127_The_custom_fields_and_geometry_of_a_device_document()
    {
        _registry.Devices = [Door(10, (_owner, WpValue.Int(7))), Door(11)];

        (await CheckAsync(DeviceEntry(11, """ "customFields":{"owner":{"k":"str","v":"A"},"state":{"k":"str","v":"good"}},"geometry":{"latitude":1,"longitude":2} """))).ShouldBeEmpty();
        (await CheckAsync(DeviceEntry(11, """ "customFields":{"owner":{"k":"int","v":1},"state":{"k":"str","v":"new"},"colour":{"k":"str","v":"red"}},"geometry":{"latitude":91} """))).ShouldBe(
        [
            "/geometry/latitude common.value.out_of_range", "/geometry/longitude common.value.required", "/customFields/owner common.value.invalid_format",
            "/customFields/state common.value.not_allowed", "/customFields/colour registry.custom_field.not_found",
        ]);
        (await CheckAsync(DeviceEntry(11, """ "customFields":{"owner":"A"} """))).ShouldBe(["/customFields/owner common.value.invalid_format"]);

        // A value from before that does not fit stands in nobody's way, as in the registry.
        (await CheckAsync(DeviceEntry(10, """ "customFields":{"owner":{"k":"int","v":7}},"geometry":{} """))).ShouldBeEmpty();

        // The definitions are those the draft leaves: a new option, a new key, a new field.
        (await CheckAsync(
            DeviceEntry(11, """ "customFields":{"condition":{"k":"str","v":"new"},"since":{"k":"str","v":"2026-12-24"}} """),
            FieldEntry(2, "condition", "enum", ""","options":["good","bad","new"]"""), FieldEntry(3, "since", "date"))).ShouldBeEmpty();
        (await CheckAsync(DeviceEntry(11, """ "customFields":{"state":{"k":"str","v":"good"}} """), FieldEntry(2, "condition", "enum", ""","options":["good","bad"]"""))).ShouldBe(
            ["/customFields/state registry.custom_field.not_found"]);
    }

    [Fact]
    public async Task CFG_U_128_A_required_field_is_asked_of_whoever_edits_the_custom_fields()
    {
        _registry.Fields = [_owner with { Required = true }, _state];
        _registry.Devices = [Door(10, (_owner, WpValue.String("A"))), Door(11)];

        (await CheckAsync(DeviceEntry(11, """ "customFields":{"state":{"k":"str","v":"good"}} """))).ShouldBe(["/customFields/owner common.value.required"]);
        (await CheckAsync(DeviceEntry(10, """ "customFields":{} """))).ShouldBe(["/customFields/owner common.value.required"]);

        // Moved, renamed or put in maintenance: a warning. An older document says nothing about custom fields.
        (await CheckAsync(DeviceEntry(11, """ "maintenance":true,"customFields":{} """))).ShouldBe(["(warning) /customFields/owner common.value.required"]);
        (await CheckAsync(DeviceEntry(11, """ "maintenance":true """))).ShouldBeEmpty();
        (await CheckAsync(DeviceEntry(10, """ "customFields":{} """), Entry("registry.customField", 1, null, EntryOperation.Delete))).ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_129_A_definition_that_changes_or_goes_says_how_many_devices_it_concerns()
    {
        _registry.Devices = [Door(10, (_state, WpValue.String("bad"))), Door(11, (_state, WpValue.String("bad")), (_owner, WpValue.String("A"))), Door(12)];

        (await CheckAsync(Entry("registry.customField", 2, null, EntryOperation.Delete))).ShouldBe(["(warning)  registry.custom_field.values_deleted 2"]);
        (await CheckAsync(FieldEntry(2, "condition", "enum", ""","required":true,"options":["bad","new"]"""))).ShouldBeEmpty();
        (await CheckAsync(FieldEntry(2, "state", "enum", ""","options":["good"]"""))).ShouldBe(["/options registry.custom_field.in_use 2"]);
        (await CheckAsync(FieldEntry(2, "state", "string"))).ShouldBe([" registry.custom_field.in_use 2"]);
        (await CheckAsync(FieldEntry(2, "state", "enum", ""","options":["good","bad"]""", "server"))).ShouldBe([" registry.custom_field.in_use 2"]);

        // Devices the draft changes itself do not count.
        (await CheckAsync(FieldEntry(2, "state", "enum", ""","options":["good"]"""), DeviceEntry(10, """ "customFields":{"state":{"k":"str","v":"good"}} """),
            DeviceEntry(11, """ "maintenance":true """))).ShouldBe(["/options registry.custom_field.in_use 1"]);
        (await CheckAsync(FieldEntry(2, "state", "enum", ""","options":["good"]"""), Entry("registry.device", 10, null, EntryOperation.Delete), DeviceEntry(11, """ "customFields":{} """))).ShouldBeEmpty();

        (await CheckAsync(FieldEntry(3, "level", "enum"))).ShouldBe(["/options common.value.required"]);
        (await CheckAsync(FieldEntry(3, "owner", "string"))).ShouldBe(["/key common.value.duplicate"]);
        (await CheckAsync(FieldEntry(3, "owner", "string", target: "server"))).ShouldBeEmpty();
        (await CheckAsync(FieldEntry(3, "owner", "string"), Entry("registry.customField", 1, null, EntryOperation.Delete))).ShouldBe(["/key common.value.duplicate"]);
    }

    [Fact]
    public async Task CFG_U_131_The_same_rules_for_locations()
    {
        var zone = Field(4, "zone", CustomFieldKind.Enum, "red", "blue") with { Target = CustomFieldTarget.Location, Required = true };
        _registry.Fields = [_owner, zone];
        _registry.Locations = [new Location(LocationId.From(Id(20)), null, LocalizedName.Of("Site"), LocationKind.Site, "/Site", 0, null, null, null, 0, 1)
        {
            CustomFields = new Dictionary<CustomFieldId, WpValue> { [zone.Id] = WpValue.String("red") },
        }];
        DraftEntry Place(int n, string fields) => Entry("registry.location", n, $$"""{"name":{"default":"X"},"customFields":{{fields}}}""");

        (await CheckAsync(Place(20, """{"zone":{"k":"str","v":"blue"}}"""))).ShouldBeEmpty();
        (await CheckAsync(Place(20, """{"zone":{"k":"str","v":"green"},"owner":{"k":"str","v":"A"}}"""))).ShouldBe(
            ["/customFields/zone common.value.not_allowed", "/customFields/owner registry.custom_field.not_found"]);
        (await CheckAsync(Place(20, "{}"))).ShouldBe(["/customFields/zone common.value.required"]);
        (await CheckAsync(Place(21, "{}"))).ShouldBe(["(warning) /customFields/zone common.value.required"]);

        (await CheckAsync(Entry("registry.customField", 4, null, EntryOperation.Delete))).ShouldBe(["(warning)  registry.custom_field.values_deleted 1"]);
        var onlyBlue = FieldEntry(4, "zone", "enum", ""","options":["blue"]""", "location");
        (await CheckAsync(onlyBlue)).ShouldBe(["/options registry.custom_field.in_use 1"]);
        (await CheckAsync(onlyBlue, Place(20, """{"zone":{"k":"str","v":"blue"}}"""))).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"latitude":48.85,"longitude":2.35}""", new string[0])]
    [InlineData("{}", new string[0])]
    [InlineData("""{"latitude":48.85}""", new[] { "/coordinates/longitude common.value.required" })]
    [InlineData("""{"latitude":91,"longitude":-181}""", new[] { "/coordinates/latitude common.value.out_of_range", "/coordinates/longitude common.value.out_of_range" })]
    public async Task CFG_U_143_Coordinates_of_the_site_and_of_a_location(string coordinates, string[] problems)
    {
        foreach (var type in new[] { "registry.site", "registry.location" })
        {
            (await CheckAsync(Entry(type, 20, $$"""{"name":{"default":"X"},"coordinates":{{coordinates}}}"""))).ShouldBe(problems);
        }
    }

    [Fact]
    public async Task CFG_U_144_Another_time_zone_of_the_site_says_what_it_moves()
    {
        var live = _registry.Site.DefaultTimezone;
        (await CheckAsync(Entry("registry.site", 1, """{"name":{"default":"X"},"timeZone":"Asia/Tokyo"}"""))).ShouldBe(["(warning) /timeZone registry.site.time_zone_moves"]);
        (await CheckAsync(Entry("registry.site", 1, $$"""{"name":{"default":"X"},"timeZone":"{{live}}"}"""))).ShouldBeEmpty();
        (await CheckAsync(Entry("registry.site", 1, """{"name":{"default":"X"}}"""))).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"skin":"ocean"}""", new string[0])]
    [InlineData("{}", new string[0])]
    [InlineData("""{"skin":"neon"}""", new[] { "/appearance/skin common.value.not_allowed" })]
    [InlineData("""{"skin":7}""", new string[0])] // the schema refuses it
    public async Task CFG_U_181_The_skin_of_the_site_is_one_the_product_has(string appearance, string[] problems) =>
        (await CheckAsync(Entry("registry.site", 1, $$"""{"name":{"default":"X"},"appearance":{{appearance}}}"""))).ShouldBe(problems);

    [Theory]
    [InlineData("""{"colours":{"dark":{"state-normal":"#4488ff"}}}""", new string[0])]
    [InlineData("""{"skin":"dawn","colours":{"dark":{"state-alarm":"#802020","sky":"#ffffff","side":"red"}}}""",
        new[] { "/appearance/colours/dark/sky common.value.not_allowed", "/appearance/colours/dark/state-alarm registry.site.colour_unreadable" })]
    public async Task CFG_U_186_The_colours_of_the_site_can_be_read(string appearance, string[] problems) =>
        (await CheckAsync(Entry("registry.site", 1, $$"""{"name":{"default":"X"},"appearance":{{appearance}}}"""))).ShouldBe(problems);

    private sealed class View(IReadOnlyCollection<DraftEntry> entries) : IDraftView
    {
        public IReadOnlyCollection<DraftEntry> Entries => entries;

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }
}
