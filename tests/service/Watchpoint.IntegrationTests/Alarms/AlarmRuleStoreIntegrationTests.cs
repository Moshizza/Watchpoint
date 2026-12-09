using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Watchpoint.Alarms;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Alarms;

/// <summary>The alarm rule store on real PostgreSQL (spec ALM §3, §8, T2.10b).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "ALM")]
public sealed class AlarmRuleStoreIntegrationTests(PostgresContainerFixture postgres) : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _owned = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }

    private static async Task<ServiceProvider> StartAsync(PostgresDatabase db)
    {
        var cs = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = cs.Host,
            ["Database:Databases:default:Port"] = cs.Port.ToString(CultureInfo.InvariantCulture),
            ["Database:Databases:default:Name"] = cs.Database,
            ["Database:Databases:default:Username"] = cs.Username,
            ["Database:Databases:default:PasswordDev"] = cs.Password,
            ["Database:Databases:default:Tls"] = "Disable",
            ["Database:AllowInsecureRemote"] = "true",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddWatchpointStorage(configuration, isDevelopment: true);
        services.AddPostgresStorage();
        services.AddWatchpointAlarmsStorage();
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IStorageStartup>().MigrateAsync(Ct);
        return provider;
    }

    private static AlarmRule Rule(string key, int priority) => new()
    {
        Id = AlarmRuleId.New(),
        Key = key,
        Name = Watchpoint.Kernel.Text.LocalizedName.Of(key),
        Scope = new RuleScope(),
        Trigger = new RuleTrigger.OnState("true"),
        Priority = priority,
        Lifecycle = new LifecyclePolicy(),
    };

    [Fact]
    public async Task ALM_I_006_Rules_and_overrides_survive_a_restart_with_versions()
    {
        var db = await postgres.CreateDatabaseAsync(nameof(AlarmRuleStoreIntegrationTests), Ct);
        _owned.Add(db);

        Guid ruleId;
        await using (var first = await StartAsync(db))
        {
            var store = first.GetRequiredService<IAlarmRuleStore>();
            var rule = Rule("it.rule", 400);
            ruleId = rule.Id.Value;
            await store.SaveRuleAsync(rule, Ct);
            await store.SaveRuleAsync(Rule("it.other", 500), Ct);
            (await store.ListRulesAsync(Ct)).Count.ShouldBe(2);
        }

        await using var second = await StartAsync(db);
        var reloaded = second.GetRequiredService<IAlarmRuleStore>();
        var rules = await reloaded.ListRulesAsync(Ct);
        rules.Select(r => r.Key).Order().ShouldBe(["it.other", "it.rule"]);
        (await reloaded.DeleteRuleAsync(AlarmRuleId.From(ruleId), Ct)).ShouldBeTrue();
        (await reloaded.DeleteRuleAsync(AlarmRuleId.From(ruleId), Ct)).ShouldBeFalse();
        (await reloaded.ListRulesAsync(Ct)).Count.ShouldBe(1);
    }
}
