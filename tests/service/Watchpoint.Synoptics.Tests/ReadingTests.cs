using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Reading;
using Xunit;
using static Watchpoint.Synoptics.Tests.Harness;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Synoptics.Tests;

public sealed class ReadingTests : IDisposable
{
    private readonly Harness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private SynopticReader Reader => _h.Get<SynopticReader>();

    private async Task PublishAsync(JsonObject plan, Guid? id = null, long version = 1)
    {
        plan["id"] = (id ?? PlanId).ToString();
        await _h.ApplyAsync(version, Entry(plan, id: id));
    }

    private static List<string> Ids(JsonObject plan) => [.. plan["elements"]!.AsArray().Select(e => (string)e!["id"]!)];

    private static string Id(long n) => TestIds.Uuid(1000 + n).ToString();

    private static JsonArray Points() => new(new JsonArray(0, 0), new JsonArray(10, 0), new JsonArray(10, 10));

    [Fact]
    public async Task SYN_U_011_What_binds_anything_the_user_may_not_see_is_left_out_whole()
    {
        var mine = _h.Door.Value.ToString();
        var theirs = _h.DoorB.Value.ToString();
        var floor = _h.Floor.Value.ToString();
        var other = _h.BuildingB.Value.ToString();
        const string Property = "doorPosition.position";
        await PublishAsync(Plan(
            _h.DoorElement(1),
            _h.DoorElement(2, _h.DoorB, x: 300),
            Element("value", 3, ("device", theirs), ("property", Property), ("label", new JsonObject { ["en"] = "Director's door" })),
            Element("zone", 4, ("points", Points()), ("location", other)),
            Element("zone", 5, ("points", Points()), ("devices", new JsonArray(mine, theirs))),
            Element("zone", 6, ("points", Points()), ("devices", new JsonArray(theirs))),
            Element("group", 7, ("children", new JsonArray(Id(1), Id(2)))),
            Element("group", 8, ("children", new JsonArray(Id(2), Id(3)))),
            Element("group", 9, ("children", new JsonArray(Id(8)))),
            Element("link", 10, ("target", new JsonObject { ["location"] = other })),
            Element("widget", 11, ("widget", "alarmList"), ("filter", new JsonObject { ["locations"] = new JsonArray(other) })),
            Element("widget", 12, ("widget", "chart"), ("series", new JsonArray(
                new JsonObject { ["device"] = mine, ["property"] = Property }, new JsonObject { ["device"] = theirs, ["property"] = Property }))),
            Element("commandButton", 13, ("device", mine), ("command", "lock.unlock")),
            Element("commandButton", 14, ("group", new JsonObject { ["types"] = new JsonArray("test.door") }), ("command", "lock.unlock")),
            Element("text", 15, ("text", new JsonObject { ["en"] = "Seen by all" }))));
        var sight = new FakeSight { Devices = [_h.Door], Locations = [_h.Floor], Covered = [] };

        var (plan, _) = (await Reader.GetAsync(PlanId, sight, Ct)).ShouldBeSuccess();

        Ids(plan).ShouldBe([Id(1), Id(5), Id(7), Id(12), Id(13), Id(15)]);
        var text = plan.ToJsonString();
        foreach (var hidden in new[] { theirs, other, "Director", Id(2), Id(3), Id(4), Id(8) })
        {
            text.ShouldNotContain(hidden);
        }

        plan["elements"]![1]!["devices"]!.AsArray().Select(d => (string)d!).ShouldBe([mine]);
        plan["elements"]![2]!["children"]!.AsArray().Select(d => (string)d!).ShouldBe([Id(1)]);
        plan["elements"]![3]!["series"]!.AsArray().ShouldHaveSingleItem();

        // Without the command right the button goes; the device stays on the plan.
        var (watching, _) = (await Reader.GetAsync(PlanId, new FakeSight { Devices = [_h.Door], Locations = [_h.Floor], Covered = [], Commandable = [] }, Ct)).ShouldBeSuccess();
        Ids(watching).ShouldBe([Id(1), Id(5), Id(7), Id(12), Id(15)]);

        // Seeing everything: all of it, the group command included.
        var (all, _) = (await Reader.GetAsync(PlanId, new FakeSight(), Ct)).ShouldBeSuccess();
        Ids(all).Count.ShouldBe(15);
    }

    [Fact]
    public async Task SYN_U_011_A_deleted_device_or_file_is_a_bare_box_for_who_sees_the_whole_place()
    {
        var file = _h.Files.Add();
        var plan = Plan(
            _h.DoorElement(1, more: ("label", new JsonObject { ["en"] = "Front" })), _h.DoorElement(2, _h.DoorB, x: 300),
            Element("image", 3, ("file", file.ToString()), ("x", 1), ("y", 2)));
        plan["location"] = _h.BuildingA.Value.ToString();
        plan["canvas"]!["background"] = new JsonObject { ["file"] = file.ToString(), ["kind"] = "image" };
        await PublishAsync(plan);
        _h.Registry.Devices.Remove(_h.Door);
        _h.Files.Remove(file);

        var (whole, _) = (await Reader.GetAsync(PlanId, new FakeSight { Covered = [_h.BuildingA] }, Ct)).ShouldBeSuccess();

        var box = whole["elements"]![0]!.AsObject();
        box.Select(p => p.Key).ShouldBe(["type", "id", "layer", "x", "y"], ignoreOrder: true);
        ((string)box["type"]!).ShouldBe("missing");
        ((string)whole["elements"]![2]!["type"]!).ShouldBe("missing");
        whole["canvas"]!.AsObject().ContainsKey("background").ShouldBeFalse();
        ((bool)whole["canvas"]!["backgroundMissing"]!).ShouldBeTrue();

        var (part, _) = (await Reader.GetAsync(PlanId, new FakeSight { Devices = [_h.DoorB], Covered = [] }, Ct)).ShouldBeSuccess();
        Ids(part).ShouldBe([Id(2)]);
        part["canvas"]!.AsObject().ContainsKey("backgroundMissing").ShouldBeFalse();
    }

    [Fact]
    public async Task SYN_U_019_The_list_holds_the_plans_the_user_may_open_and_filters_them()
    {
        Guid ground = TestIds.Uuid(101), roof = TestIds.Uuid(102), site = TestIds.Uuid(103);
        var first = Plan(_h.DoorElement(1));
        first["location"] = _h.BuildingA.Value.ToString();
        var second = Plan(_h.DoorElement(1, _h.DoorB));
        second["kind"] = "diagram";
        second["name"] = new JsonObject { ["en"] = "Roof", ["fr"] = "Toit" };
        await PublishAsync(first, ground);
        await PublishAsync(second, roof, 2);
        await PublishAsync(Plan(), site, 3);
        var all = new FakeSight();
        var oneDoor = new FakeSight { Devices = [_h.Door], Covered = [] };

        (await Reader.ListAsync(all, null, null, null, Ct)).Select(p => p.Id).ShouldBe([ground, roof, site]);
        (await Reader.ListAsync(oneDoor, null, null, null, Ct)).ShouldHaveSingleItem().Id.ShouldBe(ground);
        (await Reader.ListAsync(all, _h.BuildingA.Value, null, null, Ct)).ShouldHaveSingleItem().Id.ShouldBe(ground);
        (await Reader.ListAsync(all, null, "diagram", null, Ct)).ShouldHaveSingleItem().Id.ShouldBe(roof);
        (await Reader.ListAsync(all, null, null, "toi", Ct)).ShouldHaveSingleItem().Id.ShouldBe(roof);
        (await Reader.GetAsync(site, oneDoor, Ct)).ShouldFailWith(SynopticErrors.NotFound);
        (await Reader.GetAsync(roof, oneDoor, Ct)).ShouldFailWith(SynopticErrors.NotFound);
        (await Reader.GetAsync(TestIds.Uuid(999), all, Ct)).ShouldFailWith(SynopticErrors.NotFound);
    }

    [Fact]
    public async Task SYN_U_010_For_location_and_for_device_take_the_deepest_plan_the_user_may_open()
    {
        Guid building = TestIds.Uuid(101), floor = TestIds.Uuid(102), link = TestIds.Uuid(103);
        var above = Plan(_h.DoorElement(1));
        above["location"] = _h.BuildingA.Value.ToString();
        await PublishAsync(above, building);
        var all = new FakeSight();

        (await Reader.ForLocationAsync(_h.Floor, all, Ct))!.Id.ShouldBe(building);

        var below = Plan(_h.DoorElement(1), Element("link", 2, ("target", new JsonObject { ["synoptic"] = building.ToString() })));
        below["location"] = _h.Floor.Value.ToString();
        await PublishAsync(below, floor, 2);

        (await Reader.ForLocationAsync(_h.Floor, all, Ct))!.Id.ShouldBe(floor);
        (await Reader.ForLocationAsync(_h.BuildingA, all, Ct))!.Id.ShouldBe(building);
        (await Reader.ForLocationAsync(_h.BuildingB, all, Ct)).ShouldBeNull();
        (await Reader.ForDeviceAsync(_h.Door, all, Ct)).Select(p => p.Id).ShouldBe([floor, building]);
        (await Reader.ForDeviceAsync(_h.Door, new FakeSight { Devices = [] }, Ct)).ShouldBeEmpty();
        (await Reader.ForLocationAsync(_h.Floor, new FakeSight { Devices = [], Covered = [] }, Ct)).ShouldBeNull();

        // A link to a plan the user may not open goes with the rest of what is not theirs.
        var roof = Plan(_h.DoorElement(1, _h.DoorB), Element("link", 2, ("target", new JsonObject { ["synoptic"] = building.ToString() })));
        await PublishAsync(roof, link, 3);
        var (seen, _) = (await Reader.GetAsync(link, new FakeSight { Devices = [_h.DoorB], Covered = [] }, Ct)).ShouldBeSuccess();
        Ids(seen).ShouldBe([Id(1)]);
    }

    [Fact]
    public async Task SYN_U_116_An_editor_uses_only_plan_files_they_may_read()
    {
        var theirs = _h.Files.Add(by: Bob);
        var own = _h.Files.Add(by: Alice);
        _h.Sights.For(Alice).Configured = [];
        JsonObject With(Guid file) => Plan(Element("image", 1, ("file", file.ToString())));

        (await _h.ProblemsAsync(With(theirs))).ShouldHaveSingleItem().Code.ShouldBe(SynopticErrors.FileMissing);
        (await _h.ProblemsAsync(With(own))).ShouldBeEmpty();

        // What the published plan shows already stays.
        _h.Publish(With(theirs));
        (await _h.ProblemsAsync(With(theirs), EntryOperation.Update)).ShouldBeEmpty();
    }

    [Fact]
    public async Task SYN_U_117_Problems_say_the_same_for_a_device_that_is_not_there_and_one_that_is_not_the_editors()
    {
        _h.Sights.For(Alice).Devices = [_h.Door];
        JsonObject With(Watchpoint.Kernel.Ids.DeviceId device) => Plan(
            _h.DoorElement(1, device), Element("value", 2, ("device", device.Value.ToString()), ("property", "doorPosition.nothing")),
            Element("commandButton", 3, ("device", device.Value.ToString()), ("command", "lock.explode")));

        var hidden = await _h.ProblemsAsync(With(_h.DoorB));
        var absent = await _h.ProblemsAsync(With(TestIds.Device(99)));

        hidden.Select(p => (p.Severity, p.Code, p.Path)).ShouldBe(absent.Select(p => (p.Severity, p.Code, p.Path)));
        hidden.ShouldAllBe(p => p.Code == SynopticErrors.DeviceMissing);
    }
}
