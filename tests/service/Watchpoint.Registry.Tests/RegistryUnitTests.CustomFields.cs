using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Watchpoint.Registry.Internal.Api;
using Watchpoint.Registry.Internal.Storage;
using Xunit;

namespace Watchpoint.Registry.Tests;

// Custom fields and geometry of a device (REG §4, §6 step 9, T3.12b).
public sealed partial class RegistryUnitTests
{
    private static readonly string[] _geometryMembers = ["latitude", "longitude", "azimuth", "fieldOfView", "range"];

    private static CustomFieldDefinition Field(string key, CustomFieldKind kind, params string[] options) =>
        new(CustomFieldId.New(), CustomFieldTarget.Device, key, LocalizedName.Of(key), kind, false, options, 0);

    private Task<Result> ApplyAsync(params RegistryChange[] changes) =>
        _writer.ApplyAsync(new RegistryChangeBatch(changes), _context, TestContext.Current.CancellationToken);

    private async Task DefineAsync(params CustomFieldDefinition[] fields)
    {
        var applied = await ApplyAsync([.. fields.Select(f => new RegistryChange.UpsertCustomField(f))]);
        applied.IsSuccess.ShouldBeTrue();
    }

    private static RegistryChange.PatchDevice Set(DeviceId id, params (string Key, WpValue Value)[] values) =>
        new RegistryChange.PatchDevice(id, new DevicePatch(CustomFieldsMerge: values.ToDictionary(v => v.Key, v => v.Value)));

    private static RegistryChange.PatchDevice Place(DeviceId id, DeviceGeometryPatch? geometry) =>
        new RegistryChange.PatchDevice(id, new DevicePatch(GeometryMerge: new Optional<DeviceGeometryPatch?>(geometry)));

    private static async Task<string[]> ErrorsAsync(Task<Result> applying)
    {
        var result = await applying;
        result.IsSuccess.ShouldBeFalse();
        return [.. result.Error.FieldErrors.Select(e => $"{e.Path} {e.Code.Value}")];
    }

    [Fact]
    public async Task REG_U_075_Custom_field_values_are_checked_against_their_definition()
    {
        var (_, devices) = await SeedQueryDevicesAsync(("d", "ac.door", [], null));
        var id = devices[0].Id;
        var owner = Field("owner", CustomFieldKind.String);
        await DefineAsync(owner, Field("floor", CustomFieldKind.Int), Field("height", CustomFieldKind.Decimal), Field("open", CustomFieldKind.Bool),
            Field("installed", CustomFieldKind.Date), Field("state", CustomFieldKind.Enum, "good", "To repair"),
            Field("room", CustomFieldKind.String) with { Target = CustomFieldTarget.Location });

        (await ApplyAsync(Set(id, ("owner", WpValue.String("Security")), ("floor", WpValue.Int(3)), ("height", WpValue.Decimal(2.5m)), ("open", WpValue.Bool(true)),
            ("installed", WpValue.String("2026-02-28")), ("state", WpValue.String("To repair"))))).IsSuccess.ShouldBeTrue();
        _reader.GetDevice(id).Value.CustomFields.Count.ShouldBe(6);
        _reader.GetDevice(id).Value.CustomFields[owner.Id].ShouldBe(WpValue.String("Security"));

        const string At = "/changes/1/device/customFields/";
        (await ErrorsAsync(ApplyAsync(Set(id, ("floor", WpValue.Int(4))), Set(id, ("owner", WpValue.String(" ")), ("floor", WpValue.String("3")), ("height", WpValue.Int(2)),
            ("open", WpValue.String("yes")), ("installed", WpValue.String("2026-02-30")), ("state", WpValue.String("bad")), ("colour", WpValue.String("red")),
            ("room", WpValue.String("12")))))).ShouldBe(
            [
                At + "colour registry.custom_field.not_found", At + "room registry.custom_field.not_found",
                At + "owner common.value.required", At + "floor common.value.invalid_format", At + "height common.value.invalid_format",
                At + "open common.value.invalid_format", At + "installed common.value.invalid_format", At + "state common.value.not_allowed",
            ]);
        (await ErrorsAsync(ApplyAsync(Set(id, ("owner", WpValue.String(new string('x', 1_001))))))).ShouldBe(["/changes/0/device/customFields/owner common.value.too_long"]);

        // The same for a whole device.
        var unknown = CustomFieldId.New();
        var device = _reader.GetDevice(id).Value;
        var fields = new Dictionary<CustomFieldId, WpValue>(device.CustomFields) { [owner.Id] = WpValue.Int(1), [unknown] = WpValue.Int(1) };
        (await ErrorsAsync(ApplyAsync(new RegistryChange.UpsertDevice(device with { CustomFields = fields })))).ShouldBe(
            ["/changes/0/device/customFields/owner common.value.invalid_format", $"/changes/0/device/customFields/{unknown.Value:D} registry.custom_field.not_found"]);
        _reader.GetDevice(id).Value.Version.ShouldBe(device.Version);
    }

    [Fact]
    public async Task REG_U_076_A_required_field_never_blocks_a_write()
    {
        await DefineAsync(Field("owner", CustomFieldKind.String) with { Required = true });

        // New devices, as an integration reports them, and later changes of a device without the value.
        var (_, devices) = await SeedQueryDevicesAsync(("d", "ac.door", [], null));
        (await ApplyAsync(new RegistryChange.PatchDevice(devices[0].Id, new DevicePatch(Maintenance: true)))).IsSuccess.ShouldBeTrue();
        _reader.GetCustomFields(CustomFieldTarget.Device).Single().Required.ShouldBeTrue();
    }

    [Fact]
    public async Task REG_U_077_A_definition_in_use_changes_only_as_far_as_its_values_allow()
    {
        var (_, devices) = await SeedQueryDevicesAsync(("a", "ac.door", [], null), ("b", "ac.door", [], null));
        var state = Field("state", CustomFieldKind.Enum, "good", "bad", "unused");
        await DefineAsync(state);
        (await ApplyAsync(Set(devices[0].Id, ("state", WpValue.String("good"))), Set(devices[1].Id, ("state", WpValue.String("bad"))))).IsSuccess.ShouldBeTrue();

        // Free: key, name, required, order, a new option, an option nobody uses.
        state = state with { Key = "condition", Label = LocalizedName.Of("Condition"), Required = true, Options = ["bad", "good", "new"] };
        await DefineAsync(state);
        (await ApplyAsync(Set(devices[0].Id, ("condition", WpValue.String("new"))))).IsSuccess.ShouldBeTrue();

        async Task RefusedAsync(int count, params RegistryChange[] changes)
        {
            var result = await ApplyAsync(changes);
            result.IsSuccess.ShouldBeFalse();
            result.Error.Code.Value.ShouldBe("registry.custom_field.in_use");
            result.Error.Args["count"].ShouldBe((long)count);
        }

        var withoutBad = new RegistryChange.UpsertCustomField(state with { Options = ["good", "new"] });
        var text = new RegistryChange.UpsertCustomField(state with { Kind = CustomFieldKind.String, Options = [] });
        await RefusedAsync(1, withoutBad);
        await RefusedAsync(2, text);
        await RefusedAsync(2, new RegistryChange.UpsertCustomField(state with { Target = CustomFieldTarget.Location }));

        // The values may change in the same batch.
        (await ApplyAsync(withoutBad, Set(devices[1].Id, ("condition", WpValue.String("good"))))).IsSuccess.ShouldBeTrue();
        (await ApplyAsync(Set(devices[0].Id, ("condition", WpValue.Null)), Set(devices[1].Id, ("condition", WpValue.Null)))).IsSuccess.ShouldBeTrue();
        (await ApplyAsync(text)).IsSuccess.ShouldBeTrue();

        foreach (var (field, code) in new[]
                 {
                     (Field("x", CustomFieldKind.Enum), "required"), (Field("x", CustomFieldKind.Enum, "a", " "), "required"), (Field("x", CustomFieldKind.Enum, "a", "a"), "duplicate"),
                     (Field("x", CustomFieldKind.Enum, new string('a', 101)), "too_long"), (Field("x", CustomFieldKind.String, "a"), "not_allowed"),
                     (Field("x", CustomFieldKind.Enum, [.. Enumerable.Range(0, 201).Select(i => $"o{i}")]), "out_of_range"),
                 })
        {
            (await ErrorsAsync(ApplyAsync(new RegistryChange.UpsertCustomField(field)))).ShouldBe(["/changes/0/definition/options common.value." + code]);
        }
    }

    [Fact]
    public async Task REG_U_078_Deleting_a_definition_deletes_its_values()
    {
        var (_, devices) = await SeedQueryDevicesAsync(("a", "ac.door", [], null), ("b", "ac.door", [], null), ("c", "ac.door", [], null));
        var (owner, floor) = (Field("owner", CustomFieldKind.String), Field("floor", CustomFieldKind.Int));
        await DefineAsync(owner, floor);
        (await ApplyAsync(Set(devices[0].Id, ("owner", WpValue.String("A")), ("floor", WpValue.Int(1))), Set(devices[1].Id, ("owner", WpValue.String("B"))))).IsSuccess.ShouldBeTrue();

        // One of the holders goes in the same batch.
        (await ApplyAsync(new RegistryChange.DeleteCustomField(owner.Id), new RegistryChange.DeleteDevice(devices[1].Id, DeleteChildren: false))).IsSuccess.ShouldBeTrue();

        await using var db = new RegistryDbContext(_options, _info);
        var stored = await RegistrySnapshotLoader.LoadAsync(db, _snapshot.Site.Id, NullLogger.Instance, TestContext.Current.CancellationToken);
        foreach (var devicesNow in new[] { _snapshot.Devices, stored.Devices })
        {
            devicesNow.Count.ShouldBe(2);
            devicesNow[devices[0].Id].CustomFields.ShouldHaveSingleItem().Key.ShouldBe(floor.Id);
            devicesNow[devices[0].Id].Version.ShouldBe(3);
            devicesNow[devices[2].Id].Version.ShouldBe(1);
        }

        stored.CustomFields.Keys.ShouldBe([floor.Id]);
    }

    [Fact]
    public async Task REG_U_082_Custom_fields_of_a_location()
    {
        var zone = Field("zone", CustomFieldKind.Enum, "red", "blue") with { Target = CustomFieldTarget.Location };
        await DefineAsync(zone, Field("zone", CustomFieldKind.Int));
        RegistryChange.UpsertLocation With(params (CustomFieldId Id, WpValue Value)[] values) => new(Root with { CustomFields = values.ToDictionary(v => v.Id, v => v.Value) });
        (await ApplyAsync(With((zone.Id, WpValue.String("red"))))).IsSuccess.ShouldBeTrue();

        // Without the member the values stay, for whoever does not know of them.
        (await ApplyAsync(new RegistryChange.UpsertLocation(Root with { Notes = "x", CustomFields = null }))).IsSuccess.ShouldBeTrue();
        Root.CustomFields!.ShouldHaveSingleItem().Value.ShouldBe(WpValue.String("red"));

        (await ErrorsAsync(ApplyAsync(With((zone.Id, WpValue.String("green")))))).ShouldBe(["/changes/0/location/customFields/zone common.value.not_allowed"]);
        var ofDevices = _reader.GetCustomFields(CustomFieldTarget.Device).Single();
        (await ErrorsAsync(ApplyAsync(With((ofDevices.Id, WpValue.Int(1)))))).ShouldBe([$"/changes/0/location/customFields/{ofDevices.Id.Value:D} registry.custom_field.not_found"]);
        var inUse = await ApplyAsync(new RegistryChange.UpsertCustomField(zone with { Options = ["blue"] }));
        inUse.Error.Code.Value.ShouldBe("registry.custom_field.in_use");
        inUse.Error.Args["target"].ShouldBe("location");
        inUse.Error.Args["count"].ShouldBe(1L);

        var version = Root.Version;
        (await ApplyAsync(new RegistryChange.DeleteCustomField(zone.Id))).IsSuccess.ShouldBeTrue();
        await using var db = new RegistryDbContext(_options, _info);
        var stored = await RegistrySnapshotLoader.LoadAsync(db, _snapshot.Site.Id, NullLogger.Instance, TestContext.Current.CancellationToken);
        foreach (var root in new[] { Root, stored.Locations[Root.Id] })
        {
            root.CustomFields!.ShouldBeEmpty();
            root.Version.ShouldBe(version + 1);
        }
    }

    [Fact]
    public async Task REG_U_091_Coordinates_of_the_site_and_of_a_location()
    {
        const string Range = "common.value.out_of_range";
        RegistryChange.UpsertLocation Place(double latitude, double longitude) => new(Root with { Coordinates = new GeoPoint(latitude, longitude, null) });
        RegistryChange.UpdateSite Site(double latitude, double longitude) => new(_snapshot.Site with { Address = "1 Main Street", Coordinates = new GeoPoint(latitude, longitude, null) });

        (await ErrorsAsync(ApplyAsync(Place(90.1, 0)))).ShouldBe([$"/changes/0/location/coordinates/latitude {Range}"]);
        (await ErrorsAsync(ApplyAsync(Site(0, -180.1)))).ShouldBe([$"/changes/0/site/coordinates/longitude {Range}"]);
        (await ErrorsAsync(ApplyAsync(Site(double.NaN, 0)))).ShouldBe([$"/changes/0/site/coordinates/latitude {Range}"]);

        (await ApplyAsync(Site(-90, 180), Place(48.85, 2.35))).IsSuccess.ShouldBeTrue();
        await using var db = new RegistryDbContext(_options, _info);
        var stored = await RegistrySnapshotLoader.LoadAsync(db, _snapshot.Site.Id, NullLogger.Instance, TestContext.Current.CancellationToken);
        foreach (var (site, root) in new[] { (_reader.Site, Root), (stored.Site, stored.Locations[Root.Id]) })
        {
            (site.Address, site.Coordinates).ShouldBe(("1 Main Street", new GeoPoint(-90, 180, null)));
            root.Coordinates.ShouldBe(new GeoPoint(48.85, 2.35, null));
        }

        (await ApplyAsync(new RegistryChange.UpsertLocation(Root with { Coordinates = null }))).IsSuccess.ShouldBeTrue();
        Root.Coordinates.ShouldBeNull();
    }

    [Fact]
    public async Task REG_U_127_The_skin_of_the_site_is_checked_when_it_is_chosen_only()
    {
        RegistryChange.UpdateSite Skin(string? name) => new(_snapshot.Site with { Appearance = name is null ? null : new SiteAppearance(name) });
        async Task<SiteAppearance?> StoredAsync()
        {
            await using var db = new RegistryDbContext(_options, _info);
            return (await RegistrySnapshotLoader.LoadAsync(db, _snapshot.Site.Id, NullLogger.Instance, TestContext.Current.CancellationToken)).Site.Appearance;
        }

        Skins.Names.ShouldBe(["stone", "ocean", "beacon", "dawn"]);
        (await ErrorsAsync(ApplyAsync(Skin("neon")))).ShouldBe(["/changes/0/site/appearance/skin common.value.not_allowed"]);
        (await ApplyAsync(Skin("ocean"))).IsSuccess.ShouldBeTrue();
        _reader.Site.Appearance.ShouldBe(new SiteAppearance("ocean"));
        (await StoredAsync()).ShouldBe(new SiteAppearance("ocean"));

        // A name of another version that is stored already: nothing is refused because of it, and nothing that cannot be read stops a start.
        Skins.Check(new("neon"), new("neon"), "").ShouldBeNull();
        RegistryAppearance.Read("""{"skin":"neon"}""").ShouldBe(new SiteAppearance("neon"));
        foreach (var broken in new[] { null, "{}", "[]", "1", "no json", """{"skin":1}""" })
        {
            RegistryAppearance.Read(broken).ShouldBeNull();
        }

        (await ApplyAsync(Skin(null))).IsSuccess.ShouldBeTrue();
        (await StoredAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task REG_U_079_Geometry_merge_and_bounds()
    {
        var (_, devices) = await SeedQueryDevicesAsync(("d", "ac.door", [], null));
        var id = devices[0].Id;
        (await ApplyAsync(Place(id, new DeviceGeometryPatch(Latitude: 48.85, Longitude: 2.35, Azimuth: 0, FieldOfView: 360, Range: 10_000)))).IsSuccess.ShouldBeTrue();
        (await ApplyAsync(Place(id, new DeviceGeometryPatch(Azimuth: 90, Range: new Optional<double?>(null))))).IsSuccess.ShouldBeTrue();
        _reader.GetDevice(id).Value.Geometry.ShouldBe(new DeviceGeometry(48.85, 2.35, 90, 360));

        const string At = "/changes/0/device/geometry/";
        (await ErrorsAsync(ApplyAsync(Place(id, new DeviceGeometryPatch(90.1, -180.1, 360, 0, 0))))).ShouldBe(
            [.. _geometryMembers.Select(m => At + m + " common.value.out_of_range")]);
        (await ErrorsAsync(ApplyAsync(Place(id, new DeviceGeometryPatch(Azimuth: -1, FieldOfView: 361, Range: 10_001))))).Length.ShouldBe(3);
        (await ErrorsAsync(ApplyAsync(Place(id, new DeviceGeometryPatch(Latitude: new Optional<double?>(null)))))).ShouldBe([At + "latitude common.value.required"]);

        (await ApplyAsync(Place(id, null))).IsSuccess.ShouldBeTrue();
        _reader.GetDevice(id).Value.Geometry.ShouldBeNull();
        (await ApplyAsync(Place(id, new DeviceGeometryPatch(Azimuth: 10)), Place(id, new DeviceGeometryPatch(Azimuth: new Optional<double?>(null))))).IsSuccess.ShouldBeTrue();
        _reader.GetDevice(id).Value.Geometry.ShouldBeNull();
    }

    [Fact]
    public async Task REG_U_080_What_an_older_version_stored()
    {
        var (_, devices) = await SeedQueryDevicesAsync(("d", "ac.door", [], null));
        var floor = Field("floor", CustomFieldKind.Int);
        await DefineAsync(floor);
        await using var db = new RegistryDbContext(_options, _info);
        var values = JsonSerializer.Serialize(new Dictionary<string, WpValue> { [floor.Id.Value.ToString()] = WpValue.String("third"), [Guid.CreateVersion7().ToString()] = WpValue.Int(1) });
        await db.Devices.ExecuteUpdateAsync(d => d.SetProperty(r => r.Geometry, """{"Type":"Point","Coordinates":[2.35,48.85]}""").SetProperty(r => r.CustomFields, values),
            TestContext.Current.CancellationToken);

        var stored = await RegistrySnapshotLoader.LoadAsync(db, _snapshot.Site.Id, NullLogger.Instance, TestContext.Current.CancellationToken);
        _snapshot = new RegistrySnapshot(_snapshot.Revision, _snapshot.Site, _snapshot.Locations, _snapshot.TagFamilies, _snapshot.Tags, _snapshot.Servers, stored.Devices,
            _snapshot.Links, stored.CustomFields);

        // The point is read, the value without a definition is not; a value that does not fit stays until somebody writes it.
        var device = _reader.GetDevice(devices[0].Id).Value;
        device.Geometry.ShouldBe(new DeviceGeometry(48.85, 2.35));
        device.CustomFields.ShouldHaveSingleItem().Value.ShouldBe(WpValue.String("third"));
        (await ApplyAsync(new RegistryChange.UpsertDevice(device with { VendorName = "Renamed" }))).IsSuccess.ShouldBeTrue();
        (await ErrorsAsync(ApplyAsync(Set(device.Id, ("floor", WpValue.String("fourth")))))).ShouldHaveSingleItem();
        DeviceGeometries.Read("""{"Type":"Polygon","Coordinates":[]}""").ShouldBeNull();
    }

    [Fact]
    public void REG_U_081_Patch_body_with_custom_fields_and_geometry()
    {
        static (DevicePatch? Patch, List<string> Errors) Parse(string json)
        {
            var errors = new List<FieldError>();
            using var document = JsonDocument.Parse(json);
            return (RegistryJson.ParseDevicePatch(document.RootElement, string.Empty, errors), [.. errors.Select(e => $"{e.Path} {e.Code.Value}")]);
        }

        var patch = Parse("""{"customFields":{"owner":{"k":"str","v":"A"},"floor":null},"geometry":{"azimuth":90,"range":null}}""").Patch!;
        patch.CustomFieldsMerge.Value!["owner"].ShouldBe(WpValue.String("A"));
        patch.CustomFieldsMerge.Value!["floor"].IsNull.ShouldBeTrue();
        patch.GeometryMerge.Value.ShouldBe(new DeviceGeometryPatch(Azimuth: 90, Range: new Optional<double?>(null)));

        var cleared = Parse("""{"geometry":null}""").Patch!;
        cleared.GeometryMerge.IsSpecified.ShouldBeTrue();
        cleared.GeometryMerge.Value.ShouldBeNull();
        Parse("{}").Patch!.GeometryMerge.IsSpecified.ShouldBeFalse();

        Parse("""{"customFields":[],"geometry":7}""").Errors.ShouldBe(["/customFields common.value.invalid_format", "/geometry common.value.invalid_format"]);
        Parse("""{"customFields":{"owner":"A"},"geometry":{"range":"far","type":null}}""").Errors.ShouldBe(
            ["/customFields/owner common.value.invalid_format", "/geometry/range common.value.invalid_format", "/geometry/type common.value.not_allowed"]);
    }
}
