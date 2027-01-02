using System.Net;
using System.Net.Sockets;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Alarms;

/// <summary>The alarm rules that a package brings (spec ALM §4.4), with the real ping package.</summary>
[Trait("layer", "I")]
[Trait("spec", "ALM")]
public sealed class PackageRuleTests(PostgresContainerFixture postgres)
{
    private const string Unreachable = "std.net.unreachable";
    private const string Degraded = "std.net.degraded";
    private const string Certificate = "std.net.certificateExpiring";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALM_I_039_The_rules_of_a_package_come_with_its_first_device_and_stay_as_the_administrator_left_them()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(ALM_I_039_The_rules_of_a_package_come_with_its_first_device_and_stay_as_the_administrator_left_them), Ct,
            new ContractNodeOptions
            {
                Stage = (builtinPath, key) => PingPackage.Stage(
                    Path.Combine(ContractNode.RepositoryRoot(), "src", "integrations", "Watchpoint.Integration.Ping"), AppContext.BaseDirectory, Path.Combine(builtinPath, "ping"), key),
            });
        Rules().ShouldNotContain(r => r.Key.StartsWith("std.net.", StringComparison.Ordinal), "no device needs them yet");

        // Nothing listens there any more: the connector finds the target down.
        using var gone = new TcpListener(IPAddress.Loopback, 0);
        gone.Start();
        var port = ((IPEndPoint)gone.LocalEndpoint).Port;
        gone.Stop();
        var manager = node.Get<IConnectionManager>();
        var created = await manager.CreateAsync(new NewConnection(LocalizedName.Of("Checks"), PackageId.FromTrusted(PingPackage.Id), null, "ping.server",
            AlarmSteps.Json($$"""
                { "defaults": { "interval": "PT5S", "timeout": "PT1S", "downAfter": 1 },
                  "targets": [
                    { "id": "gone", "kind": "tcp", "address": "127.0.0.1", "port": {{port}} },
                    { "id": "web", "kind": "http", "address": "http://127.0.0.1:{{port}}/", "http": { "allowHttp": true } } ] }
                """),
            new Dictionary<string, string>(), node.Get<IRegistryReader>().Root(), AutoImport: true, StartNow: true), Builders.Context, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? null : created.Error.ToString());

        await Eventually.UntilAsync(() => AlarmSteps.Active(node).Count(a => a.RuleKey == Unreachable) == 2, TestTimeouts.Container, "both targets that do not answer raise the alarm of the package", ct: Ct);
        Rule(Unreachable).Enabled.ShouldBeTrue();
        Rule(Degraded).Enabled.ShouldBeFalse("its template is off");
        Rule(Certificate).TemplateKey.ShouldBe(Certificate);
        node.Problems().ShouldNotContain("template");

        // What an administrator changes, switches off or deletes stays so after an update of the program: the templates are read again at the start.
        var rules = node.Get<AlarmRuleService>();
        (await rules.SaveAsync(Rule(Unreachable) with { Priority = 77, Enabled = false }, create: false, Ct)).IsSuccess.ShouldBeTrue();
        (await rules.DeleteAsync(Rule(Degraded).Id, Ct)).IsSuccess.ShouldBeTrue();
        await node.RestartAsync(Ct);
        await node.Get<TemplateInstaller>().InstallAsync(Ct);

        Rule(Unreachable).Priority.ShouldBe(77);
        Rule(Unreachable).Enabled.ShouldBeFalse();
        Rules().ShouldNotContain(r => r.Key == Degraded);

        IReadOnlyList<AlarmRule> Rules() => node.Get<AlarmRuleService>().List();
        AlarmRule Rule(string key) => Rules().Single(r => r.Key == key);
    }

    [Fact]
    public async Task ALM_I_040_Every_rule_template_of_the_packages_in_the_repository_is_usable()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(ALM_I_040_Every_rule_template_of_the_packages_in_the_repository_is_usable), Ct,
            new ContractNodeOptions
            {
                Seed = false,
                Stage = (builtinPath, key) => PingPackage.Stage(
                    Path.Combine(ContractNode.RepositoryRoot(), "src", "integrations", "Watchpoint.Integration.Ping"), AppContext.BaseDirectory, Path.Combine(builtinPath, "ping"), key),
            });
        var files = Directory.EnumerateFiles(Path.Combine(ContractNode.RepositoryRoot(), "src", "integrations"), "*.json", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(Path.GetDirectoryName(f)) == "rules" && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)).ToList();
        files.Count.ShouldBeGreaterThanOrEqualTo(3);

        foreach (var file in files)
        {
            var json = await File.ReadAllTextAsync(file, Ct);
            AlarmRuleTemplates.WhyUnusableInPackage(json).ShouldBeNull(file);

            // With the types of its package, and the compiler the site has. A package that is not staged here fails: stage it.
            node.Get<AlarmRuleService>().Validate(AlarmRuleTemplates.Parse(json) with { Id = AlarmRuleId.New() }).Problems.Select(p => $"{p.Code} at {p.Path}").ShouldBeEmpty(file);
        }
    }
}
