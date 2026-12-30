using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>What an isolated host keeps while its node is busy (spec IHO §5.3, #890).</summary>
public sealed class HostQueueTests
{
    private const int Devices = 50_000;
    private const string Server = "srv";

    private static readonly string[] _paths = ["a.one", "b.two", "c.three"];

    [Fact]
    public async Task IHO_U_083_More_than_100_000_first_reports_in_one_go_all_reach_the_node()
    {
        var ct = TestContext.Current.CancellationToken;
        ProbeConnector probe = new();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        var context = HostHarness.Context();
        (await connector.InitializeAsync(context, ct)).IsSuccess.ShouldBeTrue();
        await connector.StartAsync(ct);
        var sink = probe.Context!.Sink;

        // As a refresh does: one alarm, then every property of every device, and only then a flush.
        sink.ReportEvent(new DeviceKey(Server, "d0"), "alarm.raised");
        for (var i = 0; i < Devices; i++)
        {
            var device = new DeviceKey(Server, "d" + i);
            foreach (var path in _paths)
            {
                sink.ReportProperty(device, path, WpValue.Int(i));
            }
        }

        await sink.FlushAsync(ct);

        context.Sink.Properties.Count.ShouldBe(Devices * _paths.Length);
        context.Sink.Properties.Select(p => (p.Device, p.PropertyPath)).Distinct().Count().ShouldBe(Devices * _paths.Length);
        context.Sink.Events.Count.ShouldBe(1);
        await connector.StopAsync(ct);
    }
}
