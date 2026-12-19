using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>The rule authoring helpers of the configuration UI: scope preview and condition test (spec ALM §8; ALM-U-135, ALM-U-136).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class RuleToolsTests
{
    private readonly Harness _h = new();

    private RuleTools Tools() => new(_h.Facts, _h.Environment, _h.Compiler, _h.Devices, _h.Calendars, TimeProvider.System, SiteTimeZone.FromIana("UTC").Value);

    [Fact]
    public void ALM_U_135_Scope_preview_counts_the_matching_devices_and_lists_the_first_50_by_name()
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
    public void ALM_U_136_Test_condition_evaluates_with_the_current_values_and_reports_diagnostics()
    {
        _h.Devices.Position(Ids.D1, "heldOpen");
        var tools = Tools();

        var held = tools.Test("device.doorPosition.position == \"heldOpen\"", Ids.D1).Value;
        held.Diagnostics.ShouldBeEmpty();
        held.Type.ShouldBe("bool");
        held.Value.ShouldBe(WpValue.Bool(true));
        tools.Test("device.doorPosition.position == \"heldOpen\"", Ids.D2).Value.Value.ShouldBe(WpValue.Bool(false));

        var text = tools.Test("device.doorPosition.position", Ids.D1).Value;
        text.Type.ShouldBe("string");
        text.Value.ShouldBe(WpValue.String("heldOpen"));

        var unknown = tools.Test("device.doorPosition.nonsense == 1", Ids.D1).Value;
        unknown.Value.ShouldBeNull();
        unknown.Type.ShouldBeNull();
        var error = unknown.Diagnostics.ShouldHaveSingleItem();
        error.Severity.ShouldBe("error");
        error.Code.ShouldBe(ExpressionErrors.UnknownMember);
        error.Length.ShouldBeGreaterThan(0);

        tools.Test("true", DeviceId.From(Guid.NewGuid())).Error.Code.Value.ShouldBe("registry.device.not_found");
        RuleTools.TypeName(ExprType.ListOf(ExprType.String)).ShouldBe("list<string>");
    }
}
