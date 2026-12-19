using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Alarms;

/// <summary>ALM ↔ EXP: the standard rule templates and the real expression compiler (integration matrix §3).</summary>
[Trait("layer", "C")]
[Trait("spec", "ALM")]
public sealed class AlmExpContractTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_ALM_EXP_C_001_Every_standard_rule_template_compiles_against_the_standard_library()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALM_EXP_C_001_Every_standard_rule_template_compiles_against_the_standard_library), Ct,
            new ContractNodeOptions { Seed = false });
        var templates = node.Get<IEnumerable<IAlarmRuleTemplateSource>>().OfType<StandardRuleTemplates>().Single().Templates;
        templates.Count.ShouldBeGreaterThan(5);
        var catalog = node.Get<ITypeCatalog>();
        var rules = node.Get<AlarmRuleService>();
        var installed = rules.List().ToDictionary(r => r.Key, r => r.Id, StringComparer.Ordinal);

        var problems = new List<string>();
        foreach (var template in templates)
        {
            // The types a template is for are standard types MOD knows (its expressions read their properties and events).
            foreach (var type in template.Scope.Types ?? [])
            {
                if (catalog.GetLatest(type, 1) is { IsSuccess: false })
                {
                    problems.Add($"{template.Key}: type {type} unknown to MOD");
                }
            }

            // Compiled by ALM with the real EXP compiler in the site's rule environment, as a rule made from it is. A
            // system template is already installed as a rule: it is checked as that rule (same id, so its key is its own).
            var rule = template with { Id = installed.TryGetValue(template.Key, out var id) ? id : AlarmRuleId.New() };
            var validation = rules.Validate(rule);
            problems.AddRange(validation.Problems.Select(p => $"{template.Key}: {p.Code} at {p.Path}"));
        }

        problems.ShouldBeEmpty();
    }
}
