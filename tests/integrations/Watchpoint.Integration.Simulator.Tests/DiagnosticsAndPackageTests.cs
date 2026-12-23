using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Wptypes;
using Xunit;

namespace Watchpoint.Integration.Simulator.Tests;

public sealed class DiagnosticsAndPackageTests
{
    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                return dir.FullName;
            }
        }
        throw new DirectoryNotFoundException("Could not find repo root with global.json");
    }

    [Fact]
    public async Task SIM_U_028_Diagnostics_actions()
    {
        var time = TestTime.CreateProvider();
        var json = JsonSerializer.SerializeToElement(new { mode = "embedded", doors = 1 });
        var context = new TestConnectorContext(json, time);

        var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);

        var injectArgs = JsonSerializer.SerializeToElement(new { device = "door-0001", @event = "test.event" });
        var res1 = await connector.RunActionAsync("injectEvent", injectArgs, CancellationToken.None);
        res1.IsSuccess.ShouldBeTrue();
        context.Sink.Events.Any(e => e.EventPath == "test.event").ShouldBeTrue();

        var propArgs = JsonSerializer.SerializeToElement(new { device = "door-0001", path = "doorPosition.position", value = "open" });
        var res2 = await connector.RunActionAsync("setProperty", propArgs, CancellationToken.None);
        res2.IsSuccess.ShouldBeTrue();
        connector.EmbeddedSite!.GetDeviceState("door-0001")!.Properties["doorPosition.position"].ShouldBe("open");

        var res3 = await connector.RunActionAsync("pauseActivity", JsonSerializer.SerializeToElement(new { }), CancellationToken.None);
        res3.IsSuccess.ShouldBeTrue();
        var res4 = await connector.RunActionAsync("resumeActivity", JsonSerializer.SerializeToElement(new { }), CancellationToken.None);
        res4.IsSuccess.ShouldBeTrue();

        var failArgs = JsonSerializer.SerializeToElement(new
        {
            failures = new[] { new { command = "openable.open", mode = "refuse", probability = 1.0 } },
        });
        var res5 = await connector.RunActionAsync("setFailures", failArgs, CancellationToken.None);
        res5.IsSuccess.ShouldBeTrue();

        var diag = await connector.GetDiagnosticsAsync(CancellationToken.None);
        diag.Any(d => d.Id == "mode").ShouldBeTrue();
        diag.Any(d => d.Id == "devicesCount").ShouldBeTrue();
    }

    [Fact]
    public async Task SIM_U_031_Embedded_connector_reports_the_root_server_online_once_connected()
    {
        // After a stop the runtime reported sim-root Unknown (IRT §7); the next start must undo it, or every device
        // stays stale (C-SIM §7, found by E-003).
        var json = JsonSerializer.SerializeToElement(new { mode = "embedded", doors = 1 });
        var context = new TestConnectorContext(json, TestTime.CreateProvider());
        var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);

        var health = (TestConnectionHealth)context.Health;
        for (var i = 0; i < 100 && health.Status != ConnectionStatus.Connected; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, CancellationToken.None);
        }

        health.Status.ShouldBe(ConnectionStatus.Connected);
        context.Sink.ServerHealths.ToArray().ShouldContain(h => h.ServerNativeId == "sim-root" && h.Connectivity == Connectivity.Online);
        await connector.StopAsync(CancellationToken.None);
        await connector.DisposeAsync();
    }

    [Fact]
    public async Task SIM_U_029_Regenerate_reports_inventory_change()
    {
        var time = TestTime.CreateProvider();
        var json = JsonSerializer.SerializeToElement(new { mode = "embedded", profile = "office", seed = 1 });
        var context = new TestConnectorContext(json, time);

        var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);

        var regenArgs = JsonSerializer.SerializeToElement(new { seed = 999 });
        var res = await connector.RunActionAsync("regenerate", regenArgs, CancellationToken.None);
        res.IsSuccess.ShouldBeTrue();

        context.Sink.InventoryChanges.Count.ShouldBeGreaterThanOrEqualTo(1);
        var changed = context.Sink.InventoryChanges.Last();
        changed.Servers.Any(s => s.VendorName.Contains("seed 999")).ShouldBeTrue();
    }

    [Fact]
    public void SIM_U_030_Translations_present_for_all_keys_in_en_fr_ar()
    {
        var repoRoot = FindRepoRoot();
        var pkgPath = Path.Combine(repoRoot, "src", "integrations", "Watchpoint.Integration.Simulator");
        var typesPath = Path.Combine(repoRoot, "types");
        var asmPath = typeof(SimulatorConnector).Assembly.Location;

        var stagedDir = PackageStager.Stage(pkgPath, asmPath);
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exitCode = WptypesCli.Run(["validate", stagedDir, "--with", typesPath, "--strict-i18n"], output, error);
            exitCode.ShouldBe(WptypesCli.Ok, output.ToString() + error.ToString());
        }
        finally
        {
            Directory.Delete(stagedDir, true);
        }
    }

    [Fact]
    public async Task SCM_U_042_Manifest_declares_the_actions_the_connector_runs()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "integrations", "Watchpoint.Integration.Simulator", "manifest.json")));
        var declared = manifest.RootElement.GetProperty("connectors")[0].GetProperty("diagnosticActions").EnumerateArray().Select(a => a.GetProperty("id").GetString()!).ToList();

        // setFailures takes a list of objects, which a parameter schema cannot describe (SCM §4.4): not declared (C-SIM §8).
        declared.ShouldBe(["injectEvent", "setProperty", "pauseActivity", "resumeActivity", "regenerate"], ignoreOrder: true);
        var connector = new SimulatorConnector();
        await using var disposing = connector;
        await connector.InitializeAsync(new TestConnectorContext(JsonSerializer.SerializeToElement(new { mode = "embedded", doors = 1 }), TestTime.CreateProvider()), CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);
        var args = JsonSerializer.SerializeToElement(new { device = "door-0001", @event = "test.event", path = "doorPosition.position", value = "open", seed = 2 });
        foreach (var id in declared)
        {
            (await connector.RunActionAsync(id, args, CancellationToken.None)).IsSuccess.ShouldBeTrue(id);
        }
    }
}
