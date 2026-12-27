using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.State.Tests.Support;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.State.Tests;

/// <summary>The snapshotter (spec STA §8.1).</summary>
public sealed class SnapshotTests
{
    [Fact]
    public async Task STA_U_036_Snapshot_collects_only_dirty_entities()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var devices = Enumerable.Range(0, 100).Select(_ => TestEntities.Door()).ToList();
        devices.ForEach(fixture.Registry.CreateDevice);
        (await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        fixture.Persistence.Batches.Clear();

        foreach (var device in devices.Take(3))
        {
            fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open")));
        }

        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        var written = fixture.Persistence.Batches.SelectMany(b => b.Upserts).Select(i => i.Key).ToList();
        written.Count.ShouldBe(3);
        written.ShouldBe(devices.Take(3).Select(d => d.Id.Value), ignoreOrder: true);
    }

    [Fact]
    public async Task STA_U_037_Snapshot_checkpoint_is_partition_sequence_at_collection()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        LogRecord last = null!;
        for (var i = 0; i < 5; i++)
        {
            last = fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum(i % 2 == 0 ? "open" : "closed"));
            fixture.Apply(last);
        }

        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        var partition = Partitioning.Of(device.Id);
        var batch = fixture.Persistence.Batches.Single(b => b.Partition == partition);
        batch.Consumer.ShouldBe("state");
        batch.Sequence.ShouldBe(last.Sequence);
        batch.Sequence.ShouldBe(fixture.Store.PartitionStore(partition).Sequence);
        fixture.Persistence.CheckpointOf("state", partition).ShouldBe(last.Sequence);
    }

    [Fact]
    public async Task STA_U_038_Snapshot_split_into_batches_with_checkpoint_in_last()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var now = fixture.Time.GetUtcNow();
        foreach (var id in IdsInPartition(0, 12_000))
        {
            fixture.Store.InitializeEntity(EntityInfo.Of(TestEntities.Door(id: DeviceId.From(id))), now);
        }

        fixture.Store.PartitionStore(0).Sequence = 42;

        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        var batches = fixture.Persistence.Batches.Where(b => b.Partition == 0).ToList();
        batches.Count.ShouldBe(3);
        batches.ShouldAllBe(b => b.Upserts.Count + b.Deletes.Count <= IStateStore.MaxBatchItems);
        batches.Sum(b => b.Upserts.Count).ShouldBe(12_000);
        batches[0].Sequence.ShouldBe(0);
        batches[1].Sequence.ShouldBe(0);
        batches[2].Sequence.ShouldBe(42);
    }

    [Fact]
    public async Task STA_U_039_Failed_snapshot_retried_with_merged_dirty_set()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var first = TestEntities.Door(id: DeviceId.From(IdsInPartition(5, 1).Single()));
        fixture.Registry.CreateDevice(first);
        fixture.Persistence.FailNext = 1;

        (await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeFalse();
        fixture.Persistence.Items.ShouldBeEmpty();

        var second = TestEntities.Door(id: DeviceId.From(IdsInPartition(5, 2).Last()));
        fixture.Registry.CreateDevice(second);
        fixture.Apply(fixture.Records.Property(second.Id, null, TestTypes.Position, WpValue.Enum("open")));

        (await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();

        fixture.Persistence.Items.Select(i => i.Key).ShouldBe([first.Id.Value, second.Id.Value], ignoreOrder: true);
        fixture.Persistence.CheckpointOf("state", 5).ShouldBe(fixture.Store.PartitionStore(5).Sequence);
    }

    [Fact]
    public async Task STA_U_040_Snapshot_payload_excludes_derived_fields()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Server());
        fixture.Types.Add(TestTypes.Door(staleAfter: TimeSpan.FromMinutes(10)));
        var server = TestEntities.Server();
        fixture.Registry.CreateServer(server);
        var device = TestEntities.Door(serverId: server.Id);
        fixture.Registry.CreateDevice(device);
        fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Online));
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("forced"), Quality.Good));
        fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Offline));
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        fixture.Tick(Partitioning.Of(device.Id));
        var live = fixture.Store.Get(device.Id.Value).Value;
        live.ServerUnavailable.ShouldBeTrue();
        live.Properties[TestTypes.Position].Quality.ShouldBe(Quality.Stale);

        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        var item = fixture.Persistence.Items.Single(i => i.Key == device.Id.Value);
        var json = Encoding.UTF8.GetString(item.PayloadJson.Span);
        json.ShouldNotContain("summary", Case.Insensitive);
        json.ShouldNotContain("serverUnavailable", Case.Insensitive);
        json.ShouldNotContain("overall", Case.Insensitive);
        var persisted = StateSerializer.Deserialize(item.PayloadJson.Span);
        persisted.Properties[TestTypes.Position].Quality.ShouldBe(Quality.Good);
        persisted.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("forced"));
    }

    [Fact]
    public async Task STA_U_041_Shutdown_writes_final_snapshot()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        await fixture.Recovery.RestoreAsync(CancellationToken.None);
        fixture.Recovery.StartSnapshots();
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        var record = fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open"));
        fixture.Apply(record);
        fixture.Persistence.Batches.ShouldBeEmpty();

        await fixture.Recovery.StopAsync(CancellationToken.None);

        fixture.Persistence.Items.Single().Key.ShouldBe(device.Id.Value);
        fixture.Persistence.CheckpointOf("state", Partitioning.Of(device.Id)).ShouldBe(record.Sequence);
        fixture.Snapshotter.Lag.ShouldBe(0);
    }

    [Fact]
    public async Task STA_U_101_A_node_that_did_not_read_the_stored_state_writes_none_when_it_stops()
    {
        var participant = new TestParticipant();
        var fixture = new StateFixture(participants: [participant]);

        // Its start failed before phase Recovery, e.g. because its address is in use (HST-I-013).
        await fixture.Recovery.StopAsync(CancellationToken.None);

        fixture.Persistence.Batches.ShouldBeEmpty();
        participant.CollectedPartitions.ShouldBeEmpty();
    }

    [Fact]
    public async Task STA_U_046_Snapshot_participant_collected_and_written_with_own_checkpoint()
    {
        var participant = new TestParticipant();
        var fixture = new StateFixture(participants: [participant]);
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        var record = fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open"));
        fixture.Apply(record);
        var partition = Partitioning.Of(device.Id);
        var key = Guid.NewGuid();
        participant.Pending[partition] = [new StateItem("thing", key, partition, "{\"a\":1}"u8.ToArray(), record.Sequence)];
        fixture.Persistence.FailNext = 1;
        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        participant.CollectedPartitions.Count.ShouldBe(2 * Partitioning.PartitionCount);
        fixture.Persistence.Items.ShouldContain(i => i.Kind == "thing" && i.Key == key);
        fixture.Persistence.CheckpointOf("things", partition).ShouldBe(record.Sequence);
    }

    [Fact]
    public async Task STA_U_056_Pipeline_stopping_during_a_periodic_snapshot_does_not_fail_the_shutdown()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        var record = fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open"));
        fixture.Apply(record);
        var work = new StoppingPartitionWork();
        var options = new StateOptions();
        await using var snapshotter = new Snapshotter(fixture.Store, work, fixture.Persistence, [], options, fixture.Time, NullLogger<Snapshotter>.Instance);
        snapshotter.Start();
        fixture.Time.Advance(options.SnapshotInterval);
        await work.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var stop = snapshotter.StopAsync(CancellationToken.None);
        work.Fail.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        fixture.Persistence.CheckpointOf("state", Partitioning.Of(device.Id)).ShouldBe(record.Sequence);
    }

    [Fact]
    public async Task STA_U_099_No_position_is_stored_while_records_of_the_partition_wait()
    {
        var aside = new Waiting();
        var fixture = new StateFixture(aside: aside);
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        var partition = Partitioning.Of(device.Id);
        var record = fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open"));
        fixture.Apply(record);

        aside.Partition = partition;
        (await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        fixture.Persistence.Batches.ShouldNotContain(b => b.Partition == partition);
        await fixture.Snapshotter.StopAsync(CancellationToken.None);
        fixture.Persistence.Batches.ShouldNotContain(b => b.Partition == partition);

        // Nothing waits any more: what changed meanwhile is written.
        aside.Partition = null;
        (await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        fixture.Persistence.CheckpointOf("state", partition).ShouldBe(record.Sequence);
        fixture.Persistence.Items.ShouldContain(i => i.Key == device.Id.Value);
    }

    private sealed class Waiting : IRecordsAside
    {
        public int? Partition { get; set; }

        public int Count => Partition is null ? 0 : 1;

        public long Dropped => 0;

        public DateTimeOffset? WaitingSince => null;

        public bool IsFull => false;

        public bool Any(int partition) => partition == Partition;

        public List<int> FromTheLog { get; } = [];

        public void Loaded(int partition) => FromTheLog.Add(partition);
    }

    [Fact]
    public async Task STA_U_100_What_waits_comes_from_the_log_only_when_the_stored_snapshot_replaced_the_memory()
    {
        var aside = new Waiting { Partition = 3 };
        var fixture = new StateFixture(aside: aside);
        await fixture.Recovery.RestoreAsync(CancellationToken.None);
        aside.FromTheLog.ShouldBeEmpty();

        await fixture.Recovery.LoadGainedAsync([3, 4], CancellationToken.None);
        aside.FromTheLog.ShouldBe([3, 4], ignoreOrder: true);

        // The memory is further than a stored snapshot that ends before the log begins, and it went past what waits.
        aside.FromTheLog.Clear();
        fixture.Retention.First = 100;
        fixture.Store.PartitionStore(3).Sequence = 200;
        await fixture.Recovery.LoadGainedAsync([3, 4], CancellationToken.None);
        aside.FromTheLog.ShouldNotContain(3);

        // Nor without the database.
        aside.FromTheLog.Clear();
        fixture.Persistence.FailReads = true;
        await fixture.Recovery.LoadGainedAsync([3, 4], CancellationToken.None);
        aside.FromTheLog.ShouldBeEmpty();
    }

    [Fact]
    public async Task STA_U_065_A_partition_lost_before_its_snapshot_is_written_is_left_to_the_next_owner_and_nothing_is_forgotten()
    {
        var (fixture, ownership, participant, device, thing) = await OnTwoPartitionsAsync();
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open")));
        participant.Pending[5] = [thing];

        // Lost between the collection and the write, and in the other case gained again under another lease.
        participant.Collecting = _ => ownership.Lose(5);
        (await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        ownership.Gain(5, 2);
        participant.Collecting = p => ownership.Gain(p, 3);
        (await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        fixture.Persistence.Batches.ShouldBeEmpty();

        participant.Collecting = null;
        (await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        fixture.Persistence.Items.Select(i => i.Key).ShouldBe([device.Id.Value, thing.Key], ignoreOrder: true);
    }

    [Fact]
    public async Task STA_U_066_A_snapshot_older_than_the_one_of_the_next_owner_does_not_replace_it()
    {
        var (fixture, _, participant, device, thing) = await OnTwoPartitionsAsync();
        var record = fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open"));
        fixture.Apply(record);
        participant.Pending[5] = [thing];
        var newer = record.Sequence + 10;

        // The node was paused before its write: the next owner took over and wrote.
        fixture.Persistence.BeforeWrite = async () =>
        {
            await fixture.Persistence.WriteSnapshotAsync(new StateSnapshotBatch("state", 5, newer, [], []), CancellationToken.None);
            await fixture.Persistence.WriteSnapshotAsync(new StateSnapshotBatch("things", 5, newer, [], []), CancellationToken.None);
        };
        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        fixture.Persistence.Items.ShouldBeEmpty();
        fixture.Persistence.CheckpointOf("state", 5).ShouldBe(newer);
        fixture.Persistence.CheckpointOf("things", 5).ShouldBe(newer);
        fixture.Snapshotter.Checkpoint(5).ShouldBeLessThan(newer);
    }

    [Fact]
    public async Task STA_U_067_A_job_cancelled_because_its_partition_was_lost_does_not_end_the_snapshots()
    {
        var ownership = new TestWorkOwnership();
        ownership.Gain(5, 1);
        ownership.Gain(6, 1);
        var fixture = new StateFixture();
        var written = new TestParticipant();
        var work = new LosingPartitionWork(ownership);
        await using var snapshotter = new Snapshotter(fixture.Store, work, fixture.Persistence, [written], new StateOptions(), fixture.Time, NullLogger<Snapshotter>.Instance, ownership);

        (await snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();

        written.CollectedPartitions.ShouldBe([6]);
    }

    [Fact]
    public async Task STA_U_068_A_large_snapshot_of_a_participant_moves_its_checkpoint_with_the_last_batch()
    {
        var participant = new TestParticipant();
        var fixture = new StateFixture(participants: [participant]);
        participant.Pending[0] = [.. Enumerable.Range(0, 12_000).Select(_ => new StateItem("thing", Guid.NewGuid(), 0, "{}"u8.ToArray(), 1))];
        fixture.Store.PartitionStore(0).Sequence = 42;

        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        fixture.Persistence.Batches.Where(b => b.Consumer == "things" && b.Partition == 0).Select(b => b.Sequence).ShouldBe([0, 0, 42]);
    }

    [Fact]
    public async Task STA_U_069_A_write_cancelled_at_shutdown_is_in_the_final_snapshot()
    {
        var (fixture, _, participant, device, thing) = await OnTwoPartitionsAsync();
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open")));
        participant.Pending[5] = [thing];
        fixture.Persistence.BeforeWrite = () => throw new OperationCanceledException();
        await Should.ThrowAsync<OperationCanceledException>(() => fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None));

        await fixture.Snapshotter.StopAsync(CancellationToken.None);

        fixture.Persistence.Items.Select(i => i.Key).ShouldBe([device.Id.Value, thing.Key], ignoreOrder: true);
    }

    /// <summary>A node with partitions 5 and 6, a door and an item of a participant in 5; everything is written.</summary>
    private static async Task<(StateFixture Fixture, TestWorkOwnership Ownership, TestParticipant Participant, Device Device, StateItem Thing)> OnTwoPartitionsAsync()
    {
        var ownership = new TestWorkOwnership();
        ownership.Gain(5, 1);
        ownership.Gain(6, 1);
        var participant = new TestParticipant();
        var fixture = new StateFixture(participants: [participant], ownership: ownership);
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door(id: DeviceId.From(IdsInPartition(5, 1).Single()));
        fixture.Registry.CreateDevice(device);
        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        fixture.Persistence.Batches.Clear();
        await fixture.Persistence.WriteSnapshotAsync(new StateSnapshotBatch("state", 5, 0, [], [new StateItemKey("device", device.Id.Value)]), CancellationToken.None);
        fixture.Persistence.Batches.Clear();
        return (fixture, ownership, participant, device, new StateItem("thing", Guid.NewGuid(), 5, "{}"u8.ToArray(), 1));
    }

    internal static List<Guid> IdsInPartition(int partition, int count)
    {
        var result = new List<Guid>(count);
        while (result.Count < count)
        {
            var id = Guid.NewGuid();
            if (Partitioning.Of(id) == partition)
            {
                result.Add(id);
            }
        }

        return result;
    }
}

/// <summary>A snapshot participant that hands out what a test put in <see cref="Pending"/> and records restores.</summary>
internal sealed class TestParticipant : ISnapshotParticipant
{
    public string Consumer => "things";

    public string Kind => "thing";

    public Dictionary<int, List<StateItem>> Pending { get; } = [];

    public List<int> CollectedPartitions { get; } = [];

    public Dictionary<int, IReadOnlyList<StateItem>> Restored { get; } = [];

    public Dictionary<int, long> RestoredCheckpoints { get; } = [];

    /// <summary>Called for partition 5 at the end of its collection.</summary>
    public Action<int>? Collecting { get; set; }

    public SnapshotContribution Collect(int partition)
    {
        if (partition == 5)
        {
            Collecting?.Invoke(partition);
        }

        CollectedPartitions.Add(partition);
        return Pending.Remove(partition, out var items) ? new SnapshotContribution(items, []) : new SnapshotContribution([], []);
    }

    public void Restore(int partition, IReadOnlyList<StateItem> items) => Restored[partition] = items;

    /// <summary>Where the state in memory stands, and where the <c>WP_SYS</c> position of a stored one.</summary>
    public Dictionary<int, SnapshotPosition> Positions { get; } = [];

    public long StoredSystem { get; set; }

    public Dictionary<int, (SnapshotPosition Position, bool Reset)> Continued { get; } = [];

    public void GoOn(int partition, SnapshotPosition position, bool reset) => Continued[partition] = (position, reset);

    public SnapshotPosition Position(int partition) => Positions.GetValueOrDefault(partition);

    public SnapshotPosition StoredPosition(long checkpoint, IReadOnlyList<StateItem> items) => new(checkpoint, StoredSystem);

    public void RestoreCheckpoint(int partition, long checkpoint) => RestoredCheckpoints[partition] = checkpoint;
}

/// <summary>Partition work as the router does it when a partition is lost while a job waits: the first job is cancelled, later ones run in place.</summary>
internal sealed class LosingPartitionWork(TestWorkOwnership ownership) : IPartitionWork
{
    private bool _lost;

    public Task RunAsync(int partition, Action work, CancellationToken ct)
    {
        if (!_lost)
        {
            _lost = true;
            ownership.Lose(partition);
            return Task.FromCanceled(new CancellationToken(canceled: true));
        }

        work();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Partition work whose first job waits for <see cref="Fail"/>, then fails as the partition router does once the
/// pipeline is stopping (<c>pipeline.log.unavailable</c>); later jobs run in place.
/// </summary>
internal sealed class StoppingPartitionWork : IPartitionWork
{
    private int _calls;

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task RunAsync(int partition, Action work, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _calls) > 1)
        {
            work();
            return;
        }

        Entered.SetResult();
        await Fail.Task.ConfigureAwait(false);
        throw new PipelineException(PipelineErrors.LogUnavailable("The pipeline is stopping."));
    }
}
