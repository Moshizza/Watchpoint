using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Events.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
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

    private RuleCompiler Compiler(ServiceProvider provider) => new(
        provider.GetRequiredService<IExpressionCompiler>(),
        new SiteRuleEnvironment(provider.GetRequiredService<ITypeCatalog>(), provider.GetRequiredService<ISystemEventCatalogue>(), new FakeCalendars(), facts: _facts));
}
