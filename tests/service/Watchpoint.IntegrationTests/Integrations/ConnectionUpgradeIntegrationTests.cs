using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Documents;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>A package upgrade of a connection on a real node: PostgreSQL, vault, load contexts (IRT §11, T4.09).</summary>
[Trait("layer", "I")]
[Trait("spec", "IRT")]
public sealed class ConnectionUpgradeIntegrationTests(PostgresContainerFixture postgres)
{
    private const string Package = "vendor.upg";
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(60);
    private static readonly SemVersion _old = new(1, 0, 0);
    private static readonly SemVersion _next = new(1, 1, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_I_017_An_upgrade_is_kept_and_another_rolled_back_with_settings_secrets_and_store_as_before()
    {
        var settings = new Dictionary<string, string?> { ["Upgrade:Stability"] = "PT1S" };
        await using var node = await ConnectionNode.StartAsync(postgres, "i017",
            new NodeOptions([], settings, null) { Packages = [Version("1.0.0"), Version("1.1.0")] }, Ct);
        var upgrades = node.Services.GetRequiredService<IConnectionUpgrades>();
        var good = await CreateAsync(node, "Good", fail: false);
        var bad = await CreateAsync(node, "Bad", fail: true);
        var before = node.Connections.Get(bad).Value;
        var keys = new Dictionary<string, string> { ["apiKey"] = "Upgrade-Key-2026" };

        foreach (var id in new[] { good, bad })
        {
            var started = await upgrades.StartUpgradeAsync(id, _next, keys, ConnectionIntegrationTests.Context, Ct);
            started.IsSuccess.ShouldBeTrue(started.IsSuccess ? null : started.Error.Code.Value);
        }

        await EndsAsync(node, upgrades, good, UpgradePhase.Upgraded);
        await EndsAsync(node, upgrades, bad, UpgradePhase.RolledBack);

        var kept = node.Connections.Get(good).Value;
        kept.PackageVersion.ShouldBe(_next);
        kept.Settings.GetProperty("migrated").GetInt32().ShouldBe(1);
        kept.Secrets.Keys.ShouldBe(["password", "apiKey"], ignoreOrder: true);
        (await node.StoreValueAsync(good, "cursor", Ct)).ShouldBe(new byte[] { 2 });

        var back = node.Connections.Get(bad).Value;
        back.PackageVersion.ShouldBe(_old);
        // jsonb keeps the value, not the spacing.
        JsonElement.DeepEquals(back.Settings, before.Settings).ShouldBeTrue(back.Settings.GetRawText());
        back.Secrets.ShouldBe(before.Secrets);
        (await node.StoreValueAsync(bad, "cursor", Ct)).ShouldBe(new byte[] { 1 }, "the new version never connected");
        (await node.StoreValueAsync(bad, "leftover", Ct)).ShouldBeNull();
        await Eventually.UntilAsync(() => node.Connections.GetStatus(bad).State == ConnectionState.Connected, _wait, "the old version runs again", ct: Ct);
        (await upgrades.GetUpgradeAsync(bad, Ct))!.Reason!.Key.ShouldBe("irt.upgrade.faulted");

        var finished = await node.ScalarAsync<long>(
            "SELECT count(*) FROM wp_integrations.connection_upgrades WHERE finished_at IS NOT NULL AND old_settings IS NULL " +
            "AND old_secrets = '{}'::jsonb AND new_secrets = '{}'::jsonb AND store = '{}'::jsonb AND NOT secrets_pending", Ct);
        finished.ShouldBe(2, "neither record keeps anything of the settings, secrets or store");
    }

    private static async Task<ConnectionId> CreateAsync(ConnectionNode node, string name, bool fail)
    {
        var created = await node.Connections.CreateAsync(new NewConnection(LocalizedName.Of(name), PackageId.FromTrusted(Package), _old, Package + ".server",
            JsonSerializer.SerializeToElement(new { fail }), new Dictionary<string, string> { ["password"] = "Upgrade-Pa55word" }, node.Root, AutoImport: true, StartNow: true),
            ConnectionIntegrationTests.Context, Ct);
        await Eventually.UntilAsync(() => node.Connections.GetStatus(created.Value).State == ConnectionState.Connected, _wait, name + " connected", ct: Ct);
        return created.Value;
    }

    private static Task EndsAsync(ConnectionNode node, IConnectionUpgrades upgrades, ConnectionId id, UpgradePhase phase) =>
        Eventually.UntilAsync(async () => (await upgrades.GetUpgradeAsync(id, Ct))?.Phase == phase && !node.Connections.GetStatus(id).Upgrading, _wait,
            $"the upgrade ends {phase}", ct: Ct);

    /// <summary>1.0.0 writes cursor 1; 1.1.0 writes cursor 2 and, told to fail, another key before its start throws.</summary>
    private static TestPackage Version(string version)
    {
        var package = new TestPackage(Package, version);
        var next = version != "1.0.0";
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Watchpoint.Integration.Abstractions;
            using Watchpoint.Integration.Abstractions.Context;
            using Watchpoint.Integration.Abstractions.Model;
            using Watchpoint.Kernel.Results;
            using Watchpoint.Kernel.Values;

            namespace {{package.AssemblyName}};

            [Connector("{{package.ServerType}}")]
            public sealed class TestConnector : IConnector
            {
                private IConnectorContext _ctx = null!;

                public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
                {
                    _ctx = context;
                    return ValueTask.FromResult(Result.Success());
                }

                public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());

                public async ValueTask StartAsync(CancellationToken ct)
                {
                    await _ctx.Store.SetAsync("cursor", new byte[] { {{(next ? 2 : 1)}} }, ct);
                    if ({{(next ? "true" : "false")}} && _ctx.Settings.GetProperty("fail").GetBoolean())
                    {
                        await _ctx.Store.SetAsync("leftover", new byte[] { 3 }, ct);
                        throw new InvalidOperationException("planned failure of the new version");
                    }

                    _ctx.Health.Report(ConnectionStatus.Connected);
                }

                public ValueTask StopAsync(CancellationToken ct) => default;

                public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(new InventorySnapshot(
                    new[] { new InventoryServerItem("root", null, "generic.server", "1.0", "Upg", new Dictionary<string, WpValue>()) },
                    Array.Empty<InventoryDeviceItem>(),
                    true));

                public ValueTask DisposeAsync() => default;
            }
            """;
        package.WithConnectorAssembly(TestAssemblies.Compile(package.AssemblyName, source), package.ConnectorClass, new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["fail"] = new JsonObject { ["type"] = "boolean" }, ["migrated"] = new JsonObject { ["type"] = "integer" } },
        });
        return next
            ? package.WithManifest(manifest =>
            {
                var connector = manifest["connectors"]![0]!;
                connector["secretsSchema"]!["fields"]!.AsArray().Add(new JsonObject { ["id"] = "apiKey", ["kind"] = "apiKey", ["required"] = true });
                connector["settingsMigrations"] = new JsonArray(new JsonObject
                {
                    ["from"] = "^1.0",
                    ["to"] = "1.1.0",
                    ["patch"] = new JsonArray(new JsonObject { ["op"] = "add", ["path"] = "/migrated", ["value"] = 1 }),
                });
            })
            : package;
    }
}
