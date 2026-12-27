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
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Attributes of devices have the type of the catalogue in rules, and stored rules from before go on (EXP §4.5, ALM §4.2; T2.08d).</summary>
public sealed class AttributeTypeTests : IDisposable
{
    private const string Before = "device.attributes.max != \"3\"";

    private readonly ServiceProvider _library = TemplateTests.StandardLibrary();
    private readonly RuleCompiler _compiler;

    public AttributeTypeTests() => _compiler = new RuleCompiler(_library.GetRequiredService<IExpressionCompiler>(),
        new SiteRuleEnvironment(_library.GetRequiredService<ITypeCatalog>(), _library.GetRequiredService<ISystemEventCatalogue>(), new FakeCalendars(), facts: new FakeFacts()));

    [Theory]
    [InlineData("device.attributes.max > 3", true)]
    [InlineData("device.measurement.value > device.attributes.max", true)]
    [InlineData("device.attributes.unit == \"Cel\"", true)]
    [InlineData("device.attributes.max > \"3\"", false)]
    [InlineData(Before, false)]
    [InlineData("device.attributes.maxx > 3", false)]
    public void ALM_U_264_A_rule_is_checked_with_the_types_of_the_attributes(string condition, bool valid) =>
        _compiler.Compile(Rule(condition, "generic.analog-input")).Success.ShouldBe(valid);

    [Fact]
    public void ALM_U_265_An_attribute_that_only_some_types_have_is_no_reason_to_refuse_a_rule() =>
        _compiler.Compile(Rule("device.attributes.max > 3", "generic.analog-input", "ac.door")).Success.ShouldBeTrue();

    [Fact]
    public async Task ALM_U_266_A_stored_rule_that_compares_as_text_goes_on_and_is_reported_until_it_is_saved()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryAlarmRuleStore();
        var set = new RuleSet();
        using var service = new AlarmRuleService(store, _compiler, set, new Harness().Overrides);
        var old = Rule(Before, "generic.analog-input") with { Version = 1 };
        await store.SaveRuleAsync(old, ct);
        await store.SaveRuleAsync(Rule("device.attributes.max > 3", "generic.analog-input") with { Key = "is.new", Version = 1 }, ct);

        var fault = (await service.LoadAsync(ct)).ShouldHaveSingleItem();

        fault.Item1.ShouldBe(old.Id);
        fault.Item2.ShouldHaveSingleItem().ShouldSatisfyAllConditions(p => p.Code.ShouldBe(AlarmErrors.RuleAttributesAsText), p => p.Path.ShouldBe("/trigger/condition"));
        service.Faults().ShouldHaveSingleItem().Rule.ShouldBe(old.Id);
        set.Index.Rules.Select(r => r.Rule.Id).ShouldContain(old.Id);
        set.Index.Rules.Count.ShouldBe(2);
        (await service.SaveAsync(old, create: false, ct)).IsSuccess.ShouldBeFalse("it is corrected when somebody saves it");
        service.Validate(old).Valid.ShouldBeFalse();
    }

    [Theory]
    [InlineData("device.attributes.wing != 3")]
    [InlineData("device.attributes.wing >")]
    public void ALM_U_267_A_stored_rule_that_was_never_valid_does_not_run(string condition)
    {
        var compiled = _compiler.Compile(Rule(condition, "generic.analog-input"), stored: true);

        compiled.Success.ShouldBeFalse();
        compiled.AttributesAsText.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("device.attributes.max != \"3\"", true)]
    [InlineData("device.attributes.max == \"3\"", false)]
    [InlineData("device.attributes.max >= \"3\"", false)]
    [InlineData("device.attributes.unit == \"Cel\" && device.attributes.max != \"x\"", true)]
    [InlineData("device.attributes.nobody == \"x\"", false)]
    public void ALM_U_268_A_stored_rule_that_compares_as_text_gives_what_it_always_gave(string condition, bool holds)
    {
        // A number is never equal to a text: that is what these rules gave, right or not.
        var harness = new Harness();
        var stored = _compiler.Compile(Rule(condition, "generic.analog-input"), stored: true);

        stored.AttributesAsText.ShouldBe(["/trigger/condition"]);
        stored.Compiled!.At("/trigger/condition")!
            .Evaluate(new EvaluationContext(Ids.T0, SiteTimeZone.FromIana("UTC").Value, Ids.D1, new Analog(), null, harness.Calendars, harness.DeviceSource!))
            .AsCondition().ShouldBe(holds);
    }

    public void Dispose() => _library.Dispose();

    private static AlarmRule Rule(string condition, params string[] types) => Harness.Rule(new RuleTrigger.OnState(condition), key: "with.attribute") with
    {
        Id = AlarmRuleId.New(),
        Scope = new RuleScope(Types: [.. types.Select(TypeId.FromTrusted)]),
    };

    /// <summary>An analog input with a maximum of 3 °C.</summary>
    private sealed class Analog : IExprObject
    {
        public bool TryGetMember(string name, out WpValue value)
        {
            value = name switch
            {
                "attributes.max" => WpValue.Decimal(3),
                "attributes.unit" => WpValue.String("Cel"),
                _ => WpValue.Null,
            };
            return !value.IsNull;
        }

        public bool HasMember(string name) => TryGetMember(name, out _);

        public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result)
        {
            result = WpValue.Null;
            return false;
        }
    }
}
