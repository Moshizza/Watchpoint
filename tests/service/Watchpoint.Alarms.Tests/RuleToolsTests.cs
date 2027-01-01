using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Api.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>The rule authoring helpers of the configuration UI: scope preview and condition test (spec ALM §8; ALM-U-135, ALM-U-136).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class RuleToolsTests
{
    private readonly Harness _h = new();

    private RuleTools Tools() => new(_h.Facts, _h.Environment, _h.Compiler, _h.Devices, _h.Calendars, TimeProvider.System, () => _h.Zone);

    [Fact]
    public void ALM_U_136_Scope_preview_counts_the_matching_devices_and_lists_the_first_50_by_name()
    {
        _h.Facts.Devices[Ids.D1] = _h.Facts.Devices[Ids.D1] with { Name = "Zulu door" };
        _h.Facts.Devices[Ids.D2] = _h.Facts.Devices[Ids.D2] with { Name = "Alpha door" };
        for (var i = 0; i < 60; i++)
        {
            var id = DeviceId.From(Guid.Parse($"00000000-0000-0000-0001-{i:D12}"));
            _h.Facts.Add(id, Ids.Floor, [Ids.Root], [Ids.Vip]);
            _h.Facts.Devices[id] = _h.Facts.Devices[id] with { Name = $"Bulk {i:D2}" };
        }

        var tools = Tools();
        var floor = tools.Preview(new RuleScope(LocationsSubtree: [Ids.Floor]));
        floor.Count.ShouldBe(62);
        floor.Sample.Count.ShouldBe(RuleTools.SampleSize);
        floor.Sample[0].Name.ShouldBe("Alpha door");
        floor.Sample[1].Name.ShouldBe("Bulk 00");
        floor.Sample[0].Type.ShouldBe(Ids.Door.Value);
        floor.Sample[0].Location.ShouldBe(Ids.Floor);

        var vipNotBulk = tools.Preview(new RuleScope(Devices: [Ids.D1, Ids.D2, Ids.D3], TagsAny: [Ids.Vip]));
        vipNotBulk.Count.ShouldBe(1);
        vipNotBulk.Sample.Single().Id.ShouldBe(Ids.D2);

        tools.Preview(new RuleScope(TagsExclude: [Ids.Vip], Devices: [Ids.D1, Ids.D2])).Sample.Select(d => d.Id).ShouldBe([Ids.D1]);
        tools.Preview(new RuleScope()).Count.ShouldBe(0);
        tools.Preview(new RuleScope(System: true)).Count.ShouldBe(0);
    }

    [Fact]
    public void ALM_U_137_Test_condition_evaluates_with_the_current_values_and_reports_diagnostics()
    {
        _h.Devices.Position(Ids.D1, "heldOpen");
        var tools = Tools();

        var held = tools.Test("device.doorPosition.position == \"heldOpen\"", Ids.D1, EverythingScope.Instance, EverythingScope.Instance).Value;
        held.Diagnostics.ShouldBeEmpty();
        held.Type.ShouldBe("bool");
        held.Value.ShouldBe(WpValue.Bool(true));
        tools.Test("device.doorPosition.position == \"heldOpen\"", Ids.D2, EverythingScope.Instance, EverythingScope.Instance).Value.Value.ShouldBe(WpValue.Bool(false));

        var text = tools.Test("device.doorPosition.position", Ids.D1, EverythingScope.Instance, EverythingScope.Instance).Value;
        text.Type.ShouldBe("string");
        text.Value.ShouldBe(WpValue.String("heldOpen"));

        var unknown = tools.Test("device.doorPosition.nonsense == 1", Ids.D1, EverythingScope.Instance, EverythingScope.Instance).Value;
        unknown.Value.ShouldBeNull();
        unknown.Type.ShouldBeNull();
        var error = unknown.Diagnostics.ShouldHaveSingleItem();
        error.Severity.ShouldBe("error");
        error.Code.ShouldBe(ExpressionErrors.UnknownMember);
        error.Length.ShouldBeGreaterThan(0);

        tools.Test("true", DeviceId.From(Guid.NewGuid()), EverythingScope.Instance, EverythingScope.Instance).Error.Code.Value.ShouldBe("registry.device.not_found");
        RuleTools.TypeName(ExprType.ListOf(ExprType.String)).ShouldBe("list<string>");
    }

    [Fact]
    public void ALM_U_285_Test_condition_does_not_know_the_personal_data_the_caller_may_not_see()
    {
        var world = new DeviceFieldTests.World { Type = Types.DoorType() };
        var opened = EventPath.FromTrusted("doorPosition.opened");
        world.Type = world.Type with
        {
            Events = new Dictionary<EventPath, EventDefinition>
            {
                [opened] = new(opened, Severity.Normal, new Watchpoint.Model.Documents.ParameterSchema(System.Text.Json.JsonDocument.Parse("{}").RootElement), ["position"]),
            },
        };
        world.Position("heldOpen", Quality.Good, DateTimeOffset.UnixEpoch);
        var rules = new StateDeviceSource(world, world, world, new PersonalData(world));
        var tools = new RuleTools(_h.Facts, _h.Environment, _h.Compiler, rules, _h.Calendars, TimeProvider.System, () => _h.Zone);
        ConditionTest Test(IVisibleScope personal) => tools.Test("device.doorPosition.position", Ids.D1, EverythingScope.Instance, personal).Value;

        Test(new Scope(Ids.D1)).Value.ShouldBe(WpValue.Enum("heldOpen"));
        (Test(new Scope(Ids.D2)).Value ?? WpValue.Null).IsNull.ShouldBeTrue("the right for another device is none here");

        // A rule itself compares with what is there.
        rules.Find(Ids.D1, DateTimeOffset.UnixEpoch).ShouldNotBeNull().TryGetMember("doorPosition.position", out var value).ShouldBeTrue();
        value.ShouldBe(WpValue.Enum("heldOpen"));
    }

    [Fact]
    public void ALM_U_286_Test_condition_has_only_the_devices_the_caller_may_see()
    {
        // D1 is a member of D2; only D1 has a state here.
        var world = new DeviceFieldTests.World { Links = [new DeviceLink(LinkId.New(), LinkKind.MemberOf, Ids.D1, Ids.D2, 1)] };
        world.Position("heldOpen", Quality.Good, DateTimeOffset.UnixEpoch);
        var devices = new StateDeviceSource(world, world, world, new PersonalData(world));
        var tools = new RuleTools(_h.Facts, _h.Environment, _h.Compiler, devices, _h.Calendars, TimeProvider.System, () => _h.Zone);

        tools.Test("true", Ids.D1, new Scope(Ids.D2), EverythingScope.Instance).Error.Code.Value.ShouldBe("registry.device.not_found");
        tools.Test("true", Ids.D1, new Scope(Ids.D1), EverythingScope.Instance).IsSuccess.ShouldBeTrue();

        WpValue? Linked(params DeviceId[] visible) =>
            tools.Test("\"heldOpen\" in linkedState(\"memberOf\", \"doorPosition.position\")", Ids.D2, new Scope(visible), EverythingScope.Instance).Value.Value;
        Linked(Ids.D2, Ids.D1).ShouldBe(WpValue.Bool(true));
        Linked(Ids.D2).ShouldBe(WpValue.Bool(false));
    }
}
