using Shouldly;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.HostProtocol;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>What the node tells a host about reports it held (spec IHO §5.3).</summary>
[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed class SettledReportsTests
{
    [Fact]
    public void IHO_U_081_What_is_settled_at_the_same_time_goes_in_one_message_for_each_batch()
    {
        var sent = new List<ObservationSettled>();
        var turns = new Queue<Action>();
        var settled = new SettledReports(sent.Add, turns.Enqueue);

        for (uint i = 0; i < 500; i++)
        {
            settled.Add(1, [i]);
        }

        settled.Add(2, [7, 9]);
        turns.Count.ShouldBe(1, "one sender at a time");
        turns.Dequeue()();

        sent.Select(m => (m.Batch, m.Items.Count)).ShouldBe([(1ul, 500), (2ul, 2)], ignoreOrder: true);
        settled.Add(3, [1]);
        turns.Dequeue()();
        sent[^1].ShouldBe(new ObservationSettled { Batch = 3, Items = { 1 } });
    }

    [Fact]
    public async Task IHO_U_082_Nothing_that_is_settled_while_the_sender_works_is_forgotten()
    {
        var ct = TestContext.Current.CancellationToken;
        var sent = new System.Collections.Concurrent.ConcurrentQueue<uint>();
        var settled = new SettledReports(m => m.Items.ToList().ForEach(sent.Enqueue), a => _ = Task.Run(a, ct));

        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(
            () =>
            {
                for (uint i = 0; i < 5_000; i++)
                {
                    settled.Add(i % 3, [((uint)t * 5_000) + i]);
                }
            },
            ct)));
        await Watchpoint.Testing.Async.Eventually.UntilAsync(() => sent.Count >= 40_000, because: "all are told", ct: ct);

        sent.Order().ShouldBe(Enumerable.Range(0, 40_000).Select(i => (uint)i));
    }
}
