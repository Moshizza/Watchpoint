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

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the watcher saw nothing after the backup: only the worker knows that the log went back
    public async Task PIP_U_120_The_owner_applies_what_a_log_put_back_holds_under_numbers_it_already_saw(bool watched)
    {
        var subscriber = new Watching();
        await using var node = new IngestHarness(null, subscriber);
        await node.StartAsync();
        await node.IngestAsync(node.PositionOf(node.Door, "closed"));
        var backup = node.Log.Broker.Take(node.Log.LogStreamName);
        await node.Watcher.CheckAllAsync(Ct);
        foreach (var code in (string[])["open", "closed", "open"])
        {
            node.Time.Advance(TimeSpan.FromMinutes(1));
            await node.IngestAsync(node.PositionOf(node.Door, code));
        }

        if (watched)
        {
            await node.Watcher.CheckAllAsync(Ct);
        }

        node.Log.Broker.Restore(backup);
        node.Time.Advance(TimeSpan.FromMinutes(1));

        // Nobody has looked at the log since it was put back: the append is the first to meet it.
        await node.IngestAsync(node.PositionOf(node.Door, "closed"));

        subscriber.Sequences.ShouldBe([1L, 2, 3, 4, 2]);
        subscriber.Replaced.ShouldContain(r => r.Position < 2);
    }

    [Fact]
    public async Task PIP_U_126_What_the_log_stores_now_is_applied_whatever_its_number_and_what_it_already_held_is_not()
    {
        var subscriber = new Watching();
        await using var node = new IngestHarness(null, subscriber);
        await node.StartAsync();
        await node.IngestAsync(node.PositionOf(node.Door, "closed"));
        var backup = node.Log.Broker.Take(node.Log.LogStreamName);
        await node.IngestAsync(node.PositionOf(node.Door, "open"));
        await node.IngestAsync(node.PositionOf(node.Door, "closed"));
        node.Log.Broker.Restore(backup);
        node.Identity.Blind = true; // nobody can tell yet that the log went back

        var forced = node.Event(node.Door);
        await node.IngestAsync(forced);
        await node.IngestAsync(node.PositionOf(node.Door, "open"));
        await node.IngestAsync(forced); // sent again

        subscriber.Sequences.ShouldBe([1L, 2, 3, 2, 3]);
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

        public ConcurrentQueue<long> Sequences { get; } = new();

        public ValueTask OnPartitionsGainedAsync(IReadOnlyCollection<int> partitions, CancellationToken ct)
        {
            Loading?.Invoke();
            return default;
        }

        public long? GetRecoveryCheckpoint(int partition) => Position;

        public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
        {
            foreach (var record in records)
            {
                Sequences.Enqueue(record.Sequence);
            }
        }

        public void OnTick(PartitionContext context) => Interlocked.Increment(ref _ticks);

        public void OnLogReplaced(int partition, long position) => Replaced.Enqueue((partition, position));
    }
}
