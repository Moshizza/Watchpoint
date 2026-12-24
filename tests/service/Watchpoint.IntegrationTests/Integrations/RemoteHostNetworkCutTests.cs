using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;
using HostState = Watchpoint.Integrations.Hosting.Contracts.HostState;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>
/// IHO-I-011. It keeps the network cut for longer than a minute and mostly waits, so it has its own class: it runs next to the other
/// remote host tests instead of after them.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "IHO")]
public sealed class RemoteHostNetworkCutTests(PostgresContainerFixture postgres) : RemoteHostTests(postgres)
{
    /// <summary>How long IHO-I-011 cuts the network: the spec's 10 minutes on a developer machine or with
    /// <c>WATCHPOINT_STRICT_TIMING=1</c> (as IHO-I-006), else 70 s, still past the host's longest reconnect delay (60 s).</summary>
    private static TimeSpan CutDuration => Environment.GetEnvironmentVariable("WATCHPOINT_STRICT_TIMING") == "1" ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(70);

    [Fact]
    public async Task IHO_I_011_A_network_cut_is_buffered_by_the_host_and_replayed_on_reconnect_without_loss()
    {
        var port = TestPorts.Free();
        await using var proxy = await ToxiproxyFixture.StartAsync(null, Ct);
        var link = await proxy.CreateProxyAsync("link", port, Ct);
        await using var node = await StartAsync("iho-i011", $"https://127.0.0.1:{port}", $"https://127.0.0.1:{link.Port}");
        var (hostId, data) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        await using var host = RemoteHostProcess.Run(data);
        await Diagnosed(node, [host], async () =>
        {
            var folder = TickerFolder(node, "i011");
            var connection = await TickerAsync(node, hostId, folder);
            var door = await DoorAsync(node);
            TickerPackage.Go(folder, 1, 100);
            await PollAsync(async () => (await Numbers(node, door)).Count == 100, "the first 100 events arrive live");

            await link.CutAsync(Ct);
            var started = TimeProvider.System.GetTimestamp();
            await HostAsync(node, hostId, h => h.State != HostState.Ready, "the node sees the link lost");

            // The host keeps running its connector: what it reports is durable in its buffer, so its flushes complete.
            TickerPackage.Go(folder, 2, 2_000);
            await Eventually.UntilAsync(() => TickerPackage.Done(folder, 2) is not null, _wait, "the connector flushed into the buffer while cut", ct: Ct);
            (await Numbers(node, door)).Count.ShouldBe(100, "nothing crossed the cut link");
            var left = CutDuration - TimeProvider.System.GetElapsedTime(started);
            if (left > TimeSpan.Zero)
            {
                await Task.Delay(left, TimeProvider.System, Ct);
            }

            await link.RestoreAsync(Ct);
            await HostAsync(node, hostId, h => h.State == HostState.Ready, "the host reconnects");
            await PollAsync(async () => (await Numbers(node, door)).Count >= 2_100, "the buffered events are replayed");

            // Event count equal: every number once, in order of source time; the replayed ones are flagged (their source time is
            // far older than Hosts:ReplayAlarmCutoff), the live ones are not.
            var events = await EventsAsync(node, door);
            events.Select(e => e.Number).ShouldBe(Enumerable.Range(1, 2_100).Select(i => (long)i), "no event lost or duplicated");
            events.Where(e => e.Number <= 100).ShouldAllBe(e => !e.Replayed);
            events.Where(e => e.Number > 100).ShouldAllBe(e => e.Replayed);
            node.Connections.GetStatus(connection).State.ShouldBe(ConnectionState.Connected);
            (await HostAsync(node, hostId, _ => true, "listed")).BufferDropped.ShouldBe(0);
        });
    }
}
