using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.Loading;
using Watchpoint.Integrations.Testing;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>A real <c>Watchpoint.IntegrationHost</c> process loading the staged simulator package (IHO §3, §6).</summary>
public sealed class IsolatedHostProcessTests
{
    [Fact]
    public async Task IHO_I_001_Real_isolated_host_process_runs_the_simulator_and_states_reach_the_node()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("wp-iho-i001-");
        try
        {
            using var key = new TestKey("test-key");
            var packageDir = SimulatorPackage.Stage(AppContext.BaseDirectory, Path.Combine(root.FullName, "simulator"), key);
            var options = new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(30), ShutdownGrace = TimeSpan.FromSeconds(5) };
            await using var harness = await HostHarness.StartAsync(options: options, launcher: new ProcessHostLauncher(options));
            var settings = JsonSerializer.SerializeToElement(new { mode = "embedded", profile = "custom", doors = 3, activity = "calm" });
            var spec = new IsolatedConnectorSpec(Guid.NewGuid(), SimulatorPackage.Id, "1.0.0", packageDir,
                "Watchpoint.Integration.Simulator::Watchpoint.Integration.Simulator.SimulatorConnector", settings, [], new HashSet<string>(StringComparer.Ordinal));

            await using var connector = harness.Connector(spec);
            using var node = HostHarness.Context(settings);
            var initialized = await connector.InitializeAsync(node, ct);
            var host = harness.Manager.Hosts.Single();
            initialized.IsSuccess.ShouldBeTrue(string.Join(Environment.NewLine, host.Process?.StderrTail ?? []));

            ConnectorFeatures.Has<IStateRefresh>(connector).ShouldBeTrue();
            var inventory = await connector.DescribeAsync(ct);
            inventory.Devices.Count.ShouldBeGreaterThanOrEqualTo(3);

            await connector.StartAsync(ct);
            await connector.RefreshAsync(RefreshScope.All, ct);
            var until = DateTimeOffset.UtcNow.AddSeconds(20);
            while (node.Sink.Properties.Count == 0 && DateTimeOffset.UtcNow < until)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
            }

            node.Sink.Properties.ShouldNotBeEmpty("states reported in the host process reach the node sink");
            node.Sink.Properties.Select(p => p.Device.NativeId).ShouldContain(id => inventory.Devices.Any(d => d.NativeId == id));
            await connector.StopAsync(ct);

            await harness.Manager.ShutdownAsync(ct);
            (await host.Process!.Exited.WaitAsync(TimeSpan.FromSeconds(30), ct)).ShouldBe(0, "a host asked to shut down exits cleanly");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
