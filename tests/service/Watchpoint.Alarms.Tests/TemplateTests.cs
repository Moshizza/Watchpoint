using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Events;
using Watchpoint.Events.Contracts;
using Watchpoint.Expressions;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>The rule templates of the standard library (spec ALM §4.4).</summary>
public sealed class TemplateTests
{
    private static readonly IReadOnlyList<AlarmRule> _templates = new StandardRuleTemplates().Templates;

    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_123_Std_templates_validate_against_the_standard_library()
    {
        using var provider = StandardLibrary();
        var catalog = provider.GetRequiredService<ITypeCatalog>();
        var environment = new SiteRuleEnvironment(catalog, provider.GetRequiredService<ISystemEventCatalogue>(), new FakeCalendars());
        var compiler = new RuleCompiler(provider.GetRequiredService<IExpressionCompiler>(), environment);

        _templates.Select(t => t.Key).ShouldBe(
        [
            "std.ac.access.denied.repeated", "std.ac.door.forced", "std.ac.door.heldOpen", "std.analog.threshold", "std.command.unverified", "std.health.fault",
            "std.health.offline", "std.intrusion.tamper", "std.intrusion.zone.alarm", "std.system.accountLocked", "std.system.breakGlass",
            "std.system.connectionFaulted",
        ]);
        foreach (var template in _templates)
        {
            template.Id.ShouldBe(default, template.Key);
            var result = compiler.Compile(template with { Id = AlarmRuleId.New() });
            result.Problems.Select(p => p.Code + " " + p.Path).ShouldBeEmpty(template.Key);
        }

        // Every template a standard type asks for exists, and every device template is asked for by a type.
        var asked = catalog.List(new TypeQuery(Role: Watchpoint.Model.Documents.TypeRole.Device)).SelectMany(t => t.DefaultAlarmRules).ToHashSet(StringComparer.Ordinal);
        asked.ShouldBeSubsetOf(_templates.Select(t => t.Key));
        _templates.Where(t => !t.Scope.System).Select(t => t.Key).ShouldBeSubsetOf(asked);
        asked.ShouldContain("std.ac.door.forced");
    }

    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_124_Unverified_command_template_raises_on_command_unverified_of_any_device()
    {
        var template = Template("std.command.unverified");
        template.Trigger.ShouldBeOfType<RuleTrigger.OnEvent>().Kinds.ShouldBe(["command.unverified"]);
        template.Priority.ShouldBe(500);
        template.Scope.Categories!.Count.ShouldBe(Enum.GetValues<Watchpoint.Model.Documents.Category>().Length, "every device");

        var h = new Harness();
        h.Environment.Kinds.Add("command.unverified");
        h.Facts.Add(Ids.D3, Ids.Root, type: TypeId.FromTrusted("generic.binary-output"), category: Watchpoint.Model.Documents.Category.Generic);
        var rule = h.Load(template with { Id = AlarmRuleId.New() });

        var raised = h.Evaluator.Process(Harness.Event("command.unverified", Ids.D3)).OfType<AlarmRequest.Raise>().ShouldHaveSingleItem();
        raised.Rule.ShouldBe(rule.Rule.Id);
        raised.Source.ShouldBe(Ids.D3);
        raised.Priority.ShouldBe(500);
        h.Evaluator.Process(Harness.Event("command.verified", Ids.D3)).OfType<AlarmRequest.Raise>().ShouldBeEmpty();
    }

    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_125_Break_glass_template_raises_a_system_alarm_at_priority_10()
    {
        var template = Template("std.system.breakGlass");
        template.Scope.System.ShouldBeTrue();
        template.Priority.ShouldBe(10);

        var h = new Harness();
        var rule = h.Load(template with { Id = AlarmRuleId.New() });

        var raised = h.Evaluator.Process(Harness.Event("sysevent:identity.breakGlassUsed", null)).OfType<AlarmRequest.Raise>().ShouldHaveSingleItem();
        raised.Rule.ShouldBe(rule.Rule.Id);
        raised.Source.ShouldBeNull();
        raised.Priority.ShouldBe(10);
        h.Evaluator.Process(Harness.Event("sysevent:identity.accountLocked", null)).OfType<AlarmRequest.Raise>().ShouldBeEmpty();
    }

    [Theory]
    [Trait("layer", "U")]
    [InlineData("""{ "key": "k", "scope": { "types": ["net.host"] }, "trigger": { "type": "health", "connectivity": ["offline"], "anyFaults": [] } }""", true)]
    [InlineData("""{ "key": "k", "scope": { "types": ["net.host"] }, "trigger": { "kind": "onHealth", "connectivity": ["offline"], "anyFaults": [] } }""", false)]
    [InlineData("""{ "key": "k", "scope": { "types": ["net.host"] }, "trigger": { "type": "event", "kinds": ["a.b"], "end": { "kind": "immediate" } } }""", false)]
    [InlineData("""{ "key": "k", "scope": { "types": ["net.host"] }, "priorty": 100 }""", false)]
    [InlineData("""{ "key": "k", "scope": { "types": ["net.host"] }, "priority": "high" }""", false)]
    [InlineData("""{ "key": "k", "scope": { "system": true } }""", false)]
    [InlineData("""{ "key": "k" }""", false)]
    [InlineData("""[]""", false)]
    public void ALM_U_338_A_rule_template_of_a_package_is_read_or_refused_with_the_reason(string json, bool usable)
    {
        var reason = AlarmRuleTemplates.WhyUnusableInPackage(json);

        (reason is null).ShouldBe(usable, reason);
        reason.ShouldNotBe("");
    }

    private static AlarmRule Template(string key) => _templates.Single(t => t.Key == key);

    internal static ServiceProvider StandardLibrary()
    {
        // The catalogue never reaches the database for the standard library: the storage is registered, not connected.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = "localhost",
            ["Database:Databases:default:Name"] = "unused",
            ["Database:Databases:default:Username"] = "unused",
            ["Database:Databases:default:PasswordDev"] = "unused",
            ["Database:Databases:default:Tls"] = "Disable",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        Watchpoint.Storage.Contracts.StorageServiceCollectionExtensions.AddWatchpointStorage(services, configuration, isDevelopment: true);
        services.AddSingleton(TimeProvider.System);
        services.AddWatchpointModel();
        services.AddWatchpointExpressions();
        services.AddWatchpointEvents(Path.GetTempPath());
        return services.BuildServiceProvider();
    }
}
