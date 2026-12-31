using System.Security.Cryptography;
using NATS.Client.JetStream;
using Shouldly;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>The start that founds a cluster is cut off in the middle (spec CLU §4.3), with real servers.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
public sealed class FirstNodeCutOffTests : FirstNodeTestBase
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task CLU_I_024_A_start_that_is_cut_off_between_the_renames_is_finished(int done)
    {
        var (a, before) = await CutOffAsync(done);

        await a.StartAsync(cluster: true);
        (await ReadAsync(a)).ShouldBe(before);
        _logs.WithEventId(1162).ShouldHaveSingleItem("copied once");
        a.First.OldLogBytes.ShouldNotBeNull();
        (await a.Peers.CountServersAsync(Ct)).ShouldBe(1);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(2, true)]
    public async Task CLU_I_024_A_start_that_is_cut_off_goes_back_when_the_node_founds_no_cluster_any_more(int done, bool routes)
    {
        var (a, before) = await CutOffAsync(done);
        a.Settings.Nats.Routes = routes ? [$"nats-route://127.0.0.1:{TestPorts.Free()}"] : [];
        if (routes)
        {
            // It is to join another cluster: alone its server does not begin, but the log of before is in its place.
            await Should.ThrowAsync<TimeoutException>(() => a.StartAsync(cluster: true));
            await a.StopAsync();
            a.Settings.Nats.Routes = [];
        }

        await a.StartAsync(cluster: false);
        (await ReadAsync(a)).ShouldBe(before);
        a.Factory.ChecksPeers.ShouldBeFalse();
        _logs.WithEventId(1174).ShouldHaveSingleItem();
        Directory.GetDirectories(a.Factory.StorePath).Select(Path.GetFileName).ShouldBe(["store"]);
        (await a.Js.PublishAsync("log.between", "x", cancellationToken: Ct)).EnsureSuccess();
        await a.StopAsync();

        // Enabled again: copied again, with the record of in between.
        await a.StartAsync(cluster: true);
        (await ReadAsync(a)).ShouldBe(before with { Last = before.Last + 1, Records = before.Records + 1 });
        a.Factory.ChecksPeers.ShouldBeTrue();
    }

    /// <summary>A node that was cut off after 0, 1 or 2 renames, or (4) after it wrote itself down as the only known node.</summary>
    private async Task<(Node Node, Seen Before)> CutOffAsync(int done)
    {
        var a = await CreateAsync(0);
        await a.StartAsync(cluster: false);
        await FillAsync(a);
        var before = await ReadAsync(a);
        await a.StopAsync();
        await a.StartAsync(cluster: true);
        a.First.Problem.ShouldBeNull(WhyNot());
        await a.StopAsync();

        var nats = a.Factory.StorePath;
        var state = Path.Combine(nats, "first-node.json");
        await File.WriteAllTextAsync(state, (await File.ReadAllTextAsync(state, Ct)).Replace("\"phase\":1", "\"phase\":0", StringComparison.Ordinal), Ct);
        if (done < 4)
        {
            File.Delete(a.Factory.PeersPath);
        }

        if (done < 3)
        {
            Directory.Move(Path.Combine(nats, "store"), Path.Combine(nats, "store-new"));
        }

        if (done < 2)
        {
            Directory.Move(Path.Combine(nats, "store-single"), Path.Combine(nats, "store"));
        }

        return (a, before);
    }
}
