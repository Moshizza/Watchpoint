using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Events.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Xunit;

namespace Watchpoint.Alarms.Tests;

public sealed class PlaceScopeTests
{
    private static readonly LocationId _room = LocationId.New();

    private readonly FakeFacts _facts = new();

    private DeviceId Add(string type)
    {
        var id = DeviceId.New();
        _facts.Devices[id] = new DeviceFacts(id, [TypeId.FromTrusted(type)], Category.AccessControl, [_room], ServerId.New(), new HashSet<TagId>());
        _facts.Revision++;
        return id;
    }

    private static AlarmRule Measurement(RuleScope scope) =>
        Harness.Rule(new RuleTrigger.OnState("device.measurement.value > 30"), key: "too.hot") with { Id = AlarmRuleId.New(), Scope = scope };

    [Fact]
    public void ALM_U_181_A_rule_limited_to_places_compiles_against_the_types_found_there()
    {
        using var provider = TemplateTests.StandardLibrary();
        var compiler = Compiler(provider);
        var analog = Add("generic.analog-input");

        compiler.Compile(Measurement(new RuleScope(Devices: [analog]))).Problems.ShouldBeEmpty();
        compiler.Compile(Measurement(new RuleScope(LocationsSubtree: [_room]))).Problems.ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_272_A_rule_may_use_a_property_only_some_types_have_behind_has()
    {
        using var provider = TemplateTests.StandardLibrary();
        var compiler = Compiler(provider);
        Add("generic.analog-input");
        Add("ac.door");
        var rule = Harness.Rule(new RuleTrigger.OnState("has(device.measurement.value) && device.measurement.value > 30"), key: "too.hot") with
        {
            Id = AlarmRuleId.New(),
            Scope = new RuleScope(LocationsSubtree: [_room]),
        };

        var compiled = compiler.Compile(rule);

        compiled.Problems.ShouldBeEmpty();
        compiler.Compile(rule, stored: true).LeftOut.ShouldBeEmpty();
        var harness = new Harness();
        compiled.Compiled!.At("/trigger/condition")!
            .Evaluate(new EvaluationContext(Ids.T0, SiteTimeZone.FromIana("UTC").Value, Ids.D1, new Door(), null, harness.Calendars, harness.DeviceSource!)).AsCondition().ShouldBeFalse();
    }

    /// <summary>A device that measures nothing.</summary>
    private sealed class Door : IExprObject
    {
        public bool TryGetMember(string name, out WpValue value)
        {
            value = WpValue.Null;
            return false;
        }

        public bool HasMember(string name) => false;

        public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result) => TryGetMember(name, out result);
    }

    [Fact]
    public void ALM_U_182_A_stored_rule_goes_on_for_the_types_that_have_its_members_and_names_the_others()
    {
        using var provider = TemplateTests.StandardLibrary();
        var compiler = Compiler(provider);
        Add("generic.analog-input");
        Add("ac.door");
        var rule = Measurement(new RuleScope(LocationsSubtree: [_room]));

        compiler.Compile(rule).Success.ShouldBeFalse("a new or edited rule is refused");
        var stored = compiler.Compile(rule, stored: true);

        stored.Success.ShouldBeTrue();
        stored.LeftOut.Select(t => t.Value).ShouldBe(["ac.door"]);
        stored.Compiled!.Rule.Scope.Types!.Select(t => t.Value).ShouldBe(["generic.analog-input"]);
    }

    [Fact]
    public void ALM_U_183_A_stored_rule_with_no_type_left_is_a_problem()
    {
        using var provider = TemplateTests.StandardLibrary();
        var compiler = Compiler(provider);
        Add("ac.door");

        compiler.Compile(Measurement(new RuleScope(LocationsSubtree: [_room])), stored: true).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ALM_U_184_A_device_of_another_type_recompiles_the_rule_and_reports_the_type_left_out()
    {
        using var provider = TemplateTests.StandardLibrary();
        var store = new InMemoryAlarmRuleStore();
        var set = new RuleSet();
        using var service = new AlarmRuleService(store, Compiler(provider), set, new Harness().Overrides);
        Add("generic.analog-input");
        await store.SaveRuleAsync(Measurement(new RuleScope(LocationsSubtree: [_room])) with { Version = 1 }, TestContext.Current.CancellationToken);
        (await service.LoadAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();
        (await service.PlacesChangedAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();

        Add("ac.door");
        var faults = await service.PlacesChangedAsync(TestContext.Current.CancellationToken);

        faults.ShouldHaveSingleItem().Problems.Single().Code.ShouldBe(AlarmErrors.RuleTypesLeftOut);
        service.Faults().ShouldBe(faults);
        set.Index.Rules.ShouldHaveSingleItem();
    }

    private RuleCompiler Compiler(ServiceProvider provider) => new(
        provider.GetRequiredService<IExpressionCompiler>(),
        new SiteRuleEnvironment(provider.GetRequiredService<ITypeCatalog>(), provider.GetRequiredService<ISystemEventCatalogue>(), new FakeCalendars(), facts: _facts));
}
