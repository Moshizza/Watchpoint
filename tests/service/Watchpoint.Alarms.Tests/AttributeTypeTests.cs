using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Attributes of devices have the type of the catalogue in rules, and stored rules go on when they do not fit (EXP §4.5, ALM §4.2; T2.08d).</summary>
public sealed class AttributeTypeTests : IDisposable
{
    private const string Before = "device.attributes.max != \"3\"";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    public async Task ALM_U_266_A_stored_rule_whose_attributes_do_not_fit_goes_on_and_is_reported()
    {
        var store = new InMemoryAlarmRuleStore();
        var set = new RuleSet();
        using var service = new AlarmRuleService(store, _compiler, set, new Harness().Overrides);
        var old = Rule(Before, "generic.analog-input") with { Version = 1 };
        await store.SaveRuleAsync(old, Ct);
        await store.SaveRuleAsync(Rule("device.attributes.max > 3", "generic.analog-input") with { Key = "is.new", Version = 1 }, Ct);

        var fault = (await service.LoadAsync(Ct)).ShouldHaveSingleItem();

        fault.Item1.ShouldBe(old.Id);
        fault.Item2.ShouldHaveSingleItem().ShouldSatisfyAllConditions(p => p.Code.ShouldBe(AlarmErrors.RuleAttributesUnchecked), p => p.Path.ShouldBe("/trigger/condition"));
        service.Faults().ShouldHaveSingleItem().Rule.ShouldBe(old.Id);
        set.Index.Rules.Count.ShouldBe(2);
        set.Index.Rules.Select(r => r.Rule.Id).ShouldContain(old.Id);
    }

    [Fact]
    public async Task ALM_U_275_The_rules_that_ask_for_a_capability_are_known_by_name()
    {
        var store = new InMemoryAlarmRuleStore();
        using var service = new AlarmRuleService(store, _compiler, new RuleSet(), new Harness().Overrides);
        foreach (var (key, condition) in new[] { ("b.asks", "has(device.measurement)"), ("a.asks", "!has(device.health)"), ("value", "has(device.measurement.value)"), ("tags", "has(device.tags)") })
        {
            await store.SaveRuleAsync(Rule(condition, "generic.analog-input") with { Key = key, Id = AlarmRuleId.New(), Version = 1 }, Ct);
        }

        (await service.LoadAsync(Ct)).ShouldBeEmpty();
        service.CheckingCapabilities.ShouldBe(["a.asks", "b.asks"]);
    }

    [Theory]
    [InlineData("device.nothing.value != 3")]
    [InlineData("device.attributes.max >")]
    public void ALM_U_267_A_stored_rule_that_is_wrong_for_another_reason_does_not_run(string condition)
    {
        var compiled = _compiler.Compile(Rule(condition, "generic.analog-input"), stored: true);

        compiled.Success.ShouldBeFalse();
        compiled.AttributesUnchecked.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("device.attributes.max != \"3\"", true)]
    [InlineData("device.attributes.max == \"3\"", false)]
    [InlineData("device.attributes.max >= \"3\"", false)]
    [InlineData("device.attributes.unit == \"Cel\" && device.attributes.max != \"x\"", true)]
    [InlineData("device.attributes.nobody == \"x\"", false)]
    public void ALM_U_268_A_stored_rule_that_compares_as_text_gives_what_it_always_gave(string condition, bool holds) =>
        // A number is never equal to a text: that is what these rules gave, right or not.
        StoredGives(condition).ShouldBe(holds);

    [Fact]
    public async Task ALM_U_269_A_stored_rule_is_refused_only_when_its_expression_changes()
    {
        using var service = new AlarmRuleService(new InMemoryAlarmRuleStore(), _compiler, new RuleSet(), new Harness().Overrides);
        var old = Rule(Before, "generic.analog-input") with { Version = 1 };
        var right = Rule("device.attributes.max > 3", "generic.analog-input") with { Key = "is.right", Version = 1 };
        service.ApplyCommitted([old, right], [], [], []);

        var off = old with { Enabled = false, Priority = 77 };
        service.Validate(off).ShouldSatisfyAllConditions(v => v.Valid.ShouldBeTrue(), v => v.Problems.ShouldHaveSingleItem().Code.ShouldBe(AlarmErrors.RuleAttributesUnchecked));
        (await service.SaveAsync(off, create: false, Ct)).Value.ShouldSatisfyAllConditions(r => r.Enabled.ShouldBeFalse(), r => r.Priority.ShouldBe(77));

        Refused(await service.SaveAsync(off with { Trigger = new RuleTrigger.OnState("device.attributes.max != \"4\"") }, create: false, Ct));
        Refused(await service.SaveAsync(off with { Key = "a.copy" }, create: true, Ct));
        Refused(await service.SaveAsync(right with { Scope = new RuleScope(Types: [TypeId.FromTrusted("ac.door")]) }, create: false, Ct));

        static void Refused(Result<AlarmRule> saved) => saved.Error.Code.Value.ShouldBe(AlarmErrors.RuleInvalid);
    }

    [Theory]
    [InlineData("device.attributes.unit > 3", false)]
    [InlineData("device.attributes.unit != true", true)]
    [InlineData("device.attributes.gone > 3 || device.attributes.max == 3", true)]
    public void ALM_U_270_A_stored_rule_goes_on_when_an_attribute_has_another_type_later_or_is_gone(string condition, bool holds) => StoredGives(condition).ShouldBe(holds);

    [Fact]
    public async Task ALM_U_271_A_draft_a_publish_and_a_rollback_keep_what_was_stored_with_a_warning()
    {
        using var service = new AlarmRuleService(new InMemoryAlarmRuleStore(), _compiler, new RuleSet(), new Harness().Overrides);
        var old = Rule(Before, "generic.analog-input") with { Version = 1 };
        var type = new AlarmRuleObjectType(service, new RuleAutomations(null));
        async Task<string> Check(string condition, bool isRollback = false)
        {
            var content = AlarmDocuments.Of(old with { Trigger = new RuleTrigger.OnState(condition), Enabled = false }).Content;
            var entry = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(AlarmDocuments.RuleType, old.Id.Value), EntryOperation.Update, 1, content, Ids.T0);
            return string.Join(' ', (await type.ValidateAsync(entry, new View(isRollback), Ct)).Select(p => $"{p.Severity} {p.Code}"));
        }

        const string Refused = "Error " + AlarmErrors.RuleExpressionInvalid;
        const string GoesOn = "Warning " + AlarmErrors.RuleAttributesUnchecked;
        (await Check(Before)).ShouldBe(Refused, "nothing like it is stored");
        (await Check(Before, isRollback: true)).ShouldBe(GoesOn, "an earlier version of it");

        service.ApplyCommitted([old], [], [], []);
        (await Check(Before)).ShouldBe(GoesOn);
        (await Check("device.attributes.max != \"4\"")).ShouldBe(Refused);
        (await Check("device.attributes.max != 4")).ShouldBeEmpty();
    }

    public void Dispose() => _library.Dispose();

    private bool StoredGives(string condition)
    {
        var harness = new Harness();
        var stored = _compiler.Compile(Rule(condition, "generic.analog-input"), stored: true);

        stored.AttributesUnchecked.ShouldHaveSingleItem().ShouldBe(KeyValuePair.Create("/trigger/condition", condition));
        return stored.Compiled!.At("/trigger/condition")!
            .Evaluate(new EvaluationContext(Ids.T0, SiteTimeZone.FromIana("UTC").Value, Ids.D1, new Analog(), null, harness.Calendars, harness.DeviceSource!)).AsCondition();
    }

    private sealed class View(bool isRollback) : IDraftView
    {
        public bool IsRollback => isRollback;

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }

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
