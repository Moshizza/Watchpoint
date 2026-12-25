using System.Collections.Concurrent;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>When a partition worker tells its subscribers that the log was replaced (spec PIP §5.6).</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class ReplacedPartitionTests
{
    private const int Position = 100;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PIP_U_111_A_replacement_from_before_the_recovery_moves_nothing()
    {
        var subscriber = new Watching();
        await using var node = new IngestHarness(null, subscriber);
        node.Identity.Replaced(2, 5); // learned from the stored row, after the workers were built

        await node.StartAsync();
        await TickAsync(node, subscriber);

        subscriber.Replaced.ShouldBeEmpty();
    }

    [Fact]
    public async Task PIP_U_112_A_replacement_between_recovery_and_start_is_told_once()
    {
        var subscriber = new Watching();
        await using var node = new IngestHarness(null, subscriber);
        await node.Router.RecoverAsync(Ct);
        node.Identity.Replaced(1, 5);

        await node.StartAsync();
        await TickAsync(node, subscriber);
        await TickAsync(node, subscriber);

        subscriber.Replaced.ShouldAllBe(r => r.Position == 4);
        subscriber.Replaced.Select(r => r.Partition).Order().ShouldBe(Enumerable.Range(0, Partitioning.PartitionCount));
    }

    [Fact]
    public async Task PIP_U_113_A_partition_gained_again_after_a_replacement_is_not_told_it_again()
    {
        var subscriber = new Watching();
        var ownership = new TestWorkOwnership();
        ownership.Gain(3, 1);
        ownership.Gain(4, 2);
        await using var node = new IngestHarness(null, null, false, ownership, subscriber);
        await node.StartAsync();
        ownership.Lose(3);
        await node.Router.OwnershipChangesApplied();
        node.Identity.Replaced(1, 5);
        await TickAsync(node, subscriber, 1); // the partition that stayed is told

        ownership.Gain(3, 3);
        await node.Router.OwnershipChangesApplied();
        await TickAsync(node, subscriber, 2);
        await TickAsync(node, subscriber, 2);

        subscriber.Replaced.Select(r => r.Partition).ShouldBe([4]);
    }

    [Fact]
    public async Task PIP_U_116_A_replacement_while_a_gained_partition_is_loaded_is_told()
    {
        var subscriber = new Watching();
        var ownership = new TestWorkOwnership();
        await using var node = new IngestHarness(null, null, false, ownership, subscriber);
        await node.StartAsync();
        subscriber.Loading = () => node.Identity.Replaced(1, 5); // after the positions were read

        ownership.Gain(3, 1);
        await node.Router.OwnershipChangesApplied();
        await TickAsync(node, subscriber, 1);

        subscriber.Replaced.ShouldBe([(3, 4L)]);
    }

    private static async Task TickAsync(IngestHarness node, Watching subscriber, int running = Partitioning.PartitionCount)
    {
        var ticks = subscriber.Ticks;
        await Eventually.UntilAsync(
            () =>
            {
                node.Time.Advance(node.Options.TickInterval);
                return subscriber.Ticks >= ticks + (2 * running);
            },
            ct: Ct);
    }

    private sealed class Watching : IPartitionSubscriber
    {
        private int _ticks;

        public ConcurrentQueue<(int Partition, long Position)> Replaced { get; } = new();

        public int Ticks => Volatile.Read(ref _ticks);

        public int Order => 100;

        public string Name => "watching";

        public Action? Loading { get; set; }

        public ValueTask OnPartitionsGainedAsync(IReadOnlyCollection<int> partitions, CancellationToken ct)
        {
            Loading?.Invoke();
            return default;
        }

        public long? GetRecoveryCheckpoint(int partition) => Position;

        public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
        {
        }

        public void OnTick(PartitionContext context) => Interlocked.Increment(ref _ticks);

        public void OnLogReplaced(int partition, long position) => Replaced.Enqueue((partition, position));
    }
}
