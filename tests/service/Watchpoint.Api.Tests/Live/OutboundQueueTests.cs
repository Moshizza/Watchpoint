using Shouldly;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Api.Tests.Live;

/// <summary>The order of the outbound queue after an overflow (spec API §8.6), without a send loop beside it.</summary>
public sealed class OutboundQueueTests
{
    [Fact]
    public async Task API_U_122_After_an_overflow_nothing_of_the_subscription_is_queued_until_its_resync()
    {
        var queue = new OutboundQueue(4, 500, TestTime.CreateProvider());
        for (var i = 1; i <= 4; i++)
        {
            Delta(queue, "slow", i).Overflowed.ShouldBeEmpty();
        }

        Delta(queue, "slow", 5).Overflowed.ShouldBe(["slow"]);

        // Each of these would take the position of the client past the five it never got.
        Delta(queue, "slow", 6).Overflowed.ShouldBeEmpty();
        queue.EnqueueSnapshot("slow", coalescable: true, 6, [new byte[] { 1 }]).Overflowed.ShouldBeEmpty();
        queue.Count.ShouldBe(0);
        Delta(queue, "other", 6);
        queue.EnqueueResync("slow", "overflow");
        queue.EnqueueSnapshot("slow", coalescable: true, 7, [new byte[] { 1 }]);
        Delta(queue, "other", 8);
        queue.Count.ShouldBe(4);
        var sent = new List<(OutKind, string?, long)>();
        while (queue.Count > 0)
        {
            var message = (await queue.DequeueAsync(TestContext.Current.CancellationToken))!;
            sent.Add((message.Kind, message.SubscriptionId, message.Sequence));
        }

        Delta(queue, "slow", 9);
        sent.Add((OutKind.Delta, "slow", (await queue.DequeueAsync(TestContext.Current.CancellationToken))!.Sequence));

        sent.ShouldBe([(OutKind.Delta, "other", 6), (OutKind.Resync, "slow", 0), (OutKind.Snapshot, "slow", 7), (OutKind.Delta, "other", 8), (OutKind.Delta, "slow", 9)]);
    }

    private static EnqueueResult Delta(OutboundQueue queue, string subscription, long sequence) =>
        queue.EnqueueDelta(subscription, coalescable: true, sequence, new TestDelta("k" + sequence, []), "k" + sequence);
}
