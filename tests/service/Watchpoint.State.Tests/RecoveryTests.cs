using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.State.Tests.Support;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.State.Tests;

/// <summary>The recovery: snapshot + replay (spec STA §8.2).</summary>
public sealed class RecoveryTests
{
    [Fact]
    public async Task STA_U_042_Recovery_from_snapshot_and_replay()
    {
        var fixture = new StateFixture();
        var (server, devices) = Seed(fixture, 6);
        fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Online));
        var values = new[] { "open", "closed", "forced" };
        var i = 0;
        while (fixture.Log.Count < 100)
        {
            var device = devices[i % devices.Count];
            fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum(values[i % 3])));
            i++;
        }

        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        while (fixture.Log.Count < 149)
        {
            var device = devices[i % devices.Count];
            fixture.Apply(i % 7 == 0
                ? fixture.Records.Event(device.Id, null, TestTypes.ForcedEvent, Severity.Alarm)
                : fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum(values[i % 3])));
            i++;
        }

        fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Offline));
        fixture.Log[^1].Sequence.ShouldBe(150);
        var expected = Normalised(fixture, devices.Select(d => d.Id.Value).Append(server.Id.Value));
        var expectedCounts = fixture.Store.Get(new AggregateScope(AggregateScopeKind.Server, server.Id.Value));

        var restarted = fixture.Restart();
        await restarted.RecoverAsync();

        Normalised(restarted, devices.Select(d => d.Id.Value).Append(server.Id.Value)).ShouldBe(expected);
        restarted.Store.Get(new AggregateScope(AggregateScopeKind.Server, server.Id.Value)).ShouldBeEquivalentTo(expectedCounts);
        restarted.Store.Get(devices[0].Id.Value).Value.ServerUnavailable.ShouldBeTrue();
        restarted.Recovery.Recovered.ShouldBeTrue();
        restarted.Store.CurrentSequence.ShouldBe(150);
    }

    [Fact]
    public async Task STA_U_043_Recovery_discards_entities_removed_from_registry()
    {
        var fixture = new StateFixture();
        var (_, devices) = Seed(fixture, 2);
        fixture.Apply(fixture.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("open")));
        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        fixture.Persistence.Items.Count(i => i.Kind == "device").ShouldBe(3);

        var restarted = fixture.Restart();
        restarted.Registry.DeleteDevice(devices[0].Id);
        await restarted.RecoverAsync();

        restarted.Store.Get(devices[0].Id.Value).IsSuccess.ShouldBeFalse();
        restarted.Store.Get(devices[1].Id.Value).IsSuccess.ShouldBeTrue();
        await restarted.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        restarted.Persistence.Items.ShouldNotContain(i => i.Key == devices[0].Id.Value);
    }

    [Fact]
    public async Task STA_U_044_Recovery_initialises_entities_missing_from_snapshot()
    {
        var fixture = new StateFixture();
        var (server, _) = Seed(fixture, 1);
        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        var before = fixture.Store.Get(new AggregateScope(AggregateScopeKind.Server, server.Id.Value)).Total;

        var restarted = fixture.Restart();
        var added = TestEntities.Door(serverId: server.Id);
        restarted.Tracker.Unsubscribe();
        restarted.Registry.CreateDevice(added);
        await restarted.RecoverAsync();

        var state = restarted.Store.Get(added.Id.Value).Value;
        state.Properties[TestTypes.Position].Value.ShouldBeNull();
        state.Summary.State.ShouldBe(OverallState.Unknown);
        restarted.Store.Get(new AggregateScope(AggregateScopeKind.Server, server.Id.Value)).Total.ShouldBe(before + 1);
    }

    [Fact]
    public async Task STA_U_045_Recovery_provides_last_values_to_pipeline_cache()
    {
        var fixture = new StateFixture();
        var (server, devices) = Seed(fixture, 2);
        fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Online, faults: ["f1"]));
        fixture.Apply(fixture.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("open"), Quality.Good));
        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        fixture.Apply(fixture.Records.Property(devices[1].Id, null, TestTypes.Position, WpValue.Enum("forced"), Quality.Uncertain));

        var restarted = fixture.Restart();
        var sink = new RecordingSink();
        await restarted.RecoverAsync(sink);

        sink.Properties.ShouldContain((devices[0].Id.Value, TestTypes.Position, WpValue.Enum("open"), Quality.Good));
        sink.Properties.ShouldContain((devices[1].Id.Value, TestTypes.Position, WpValue.Enum("forced"), Quality.Uncertain));
        sink.Properties.Count.ShouldBe(2);
        sink.Health.ShouldHaveSingleItem().Target.ShouldBe(server.Id.Value);
        sink.Health[0].Health.Connectivity.ShouldBe(Connectivity.Online);
        sink.Health[0].Health.Faults.ShouldBe(["f1"]);
    }

    [Fact]
    public async Task STA_U_047_Recovery_restores_snapshot_participants()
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
        participant.Pending[partition] = [new StateItem("thing", key, partition, "{}"u8.ToArray(), record.Sequence)];
        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        var restoredParticipant = new TestParticipant();
        var restarted = fixture.Restart([restoredParticipant]);
        await restarted.RecoverAsync();

        restoredParticipant.Restored.Count.ShouldBe(Partitioning.PartitionCount);
        restoredParticipant.Restored[partition].ShouldHaveSingleItem().Key.ShouldBe(key);
        restoredParticipant.RestoredCheckpoints[partition].ShouldBe(record.Sequence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task STA_U_063_A_failover_tells_the_open_views_which_devices_lost_or_got_back_their_server(bool ofTheServer)
    {
        // Another node wrote the health of the server. This node gains the partition of the server, or that of the devices
        // (with the server's, whose record it has to replay first).
        var fixture = new StateFixture();
        fixture.Evaluator.StaleIsUnknown = true;
        var (server, devices) = Seed(fixture, 8);
        fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Online));
        devices.ForEach(d => fixture.Apply(fixture.Records.Property(d.Id, null, TestTypes.Position, WpValue.Enum("closed"))));
        await fixture.RecoverAsync();
        var ofServer = Partitioning.Of(server.Id.Value);
        int[] gained = ofTheServer ? [ofServer] : [.. devices.Select(d => Partitioning.Of(d.Id)).Append(ofServer).Distinct()];
        using var listener = fixture.Fanout.Subscribe("view", 1_000);

        foreach (var (connectivity, unavailable) in new[] { (Connectivity.Offline, true), (Connectivity.Online, false) })
        {
            fixture.Gain(gained, fixture.Records.Health(null, server.Id, connectivity));

            var expected = unavailable ? OverallState.Unknown : OverallState.Normal;
            foreach (var device in devices)
            {
                var state = fixture.Store.Get(device.Id.Value).Value;
                state.ServerUnavailable.ShouldBe(unavailable);
                state.Summary.State.ShouldBe(expected);
            }

            fixture.Store.Get(new AggregateScope(AggregateScopeKind.Server, server.Id.Value)).ByState[expected].ShouldBeGreaterThanOrEqualTo(devices.Count);
            var changes = await ReadAsync(listener, devices.Count + 1);
            foreach (var device in devices)
            {
                var change = changes.Single(c => c.EntityId == device.Id.Value);
                change.ChangedProperties.ShouldContain(TestTypes.Position);
                change.NewOverallState.ShouldBe(expected);
            }
        }
    }

    [Fact]
    public async Task STA_U_064_After_a_restart_the_devices_of_a_lost_server_have_the_state_they_had()
    {
        var fixture = new StateFixture();
        fixture.Evaluator.StaleIsUnknown = true;
        var (server, devices) = Seed(fixture, 4);
        var scope = new AggregateScope(AggregateScopeKind.Server, server.Id.Value);
        fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Online));
        devices.ForEach(d => fixture.Apply(fixture.Records.Property(d.Id, null, TestTypes.Position, WpValue.Enum("closed"))));
        fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Offline));
        devices.ShouldAllBe(d => fixture.Store.Get(d.Id.Value).Value.Summary.State == OverallState.Unknown);
        var counts = fixture.Store.Get(scope);
        await fixture.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        var restarted = fixture.Restart();
        restarted.Evaluator.StaleIsUnknown = true;
        await restarted.RecoverAsync();

        devices.ShouldAllBe(d => restarted.Store.Get(d.Id.Value).Value.Summary.State == OverallState.Unknown);
        restarted.Store.Get(scope).ShouldBeEquivalentTo(counts);
    }

    private static async Task<List<StateChange>> ReadAsync(IStateChangeListener listener, int count)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var changes = new List<StateChange>();
        while (changes.Count < count)
        {
            changes.Add(await listener.Changes.ReadAsync(limit.Token));
        }

        return changes;
    }

    [Fact]
    public async Task STA_U_070_A_gained_partition_continues_from_the_snapshot_of_the_node_that_had_it()
    {
        // This node knows the partitions as they were; then another one has them and snapshots what happened there.
        var own = new TestParticipant();
        var node = new StateFixture(participants: [own]);
        var (server, devices) = Seed(node, 3);
        node.Apply(node.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("closed")));
        await node.RecoverAsync();
        node.Tracker.Unsubscribe();
        var theirs = new TestParticipant();
        var other = new StateFixture(previous: node, participants: [theirs]);
        other.Log.AddRange(node.Log);
        await other.RecoverAsync();
        other.Registry.DeleteDevice(devices[1].Id);
        // In another partition than the first device: in the same one, the checkpoint would be that of this device's record.
        var added = Enumerable.Range(0, 1000).Select(_ => TestEntities.Door(serverId: server.Id, locationId: server.LocationId))
            .First(d => Partitioning.Of(d.Id) != Partitioning.Of(devices[0].Id));
        other.Registry.CreateDevice(added);
        var record = other.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("forced"));
        other.Apply(record);
        other.Apply(other.Records.Property(added.Id, null, TestTypes.Position, WpValue.Enum("open")));
        var partition = Partitioning.Of(devices[0].Id);
        var key = Guid.NewGuid();
        theirs.Pending[partition] = [new StateItem("thing", key, partition, "{}"u8.ToArray(), record.Sequence)];
        await other.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        own.Restored.Clear();
        var seen = node.Store.CurrentSequence;

        await node.Recovery.LoadGainedAsync(_all, CancellationToken.None);

        Guid[] ids = [devices[0].Id.Value, devices[2].Id.Value, added.Id.Value, server.Id.Value];
        Normalised(node, ids).ShouldBe(Normalised(other, ids));
        node.Store.Get(devices[1].Id.Value).IsSuccess.ShouldBeFalse();
        var scope = new AggregateScope(AggregateScopeKind.Server, server.Id.Value);
        node.Store.Get(scope).ShouldBeEquivalentTo(other.Store.Get(scope));
        own.Restored[partition].ShouldHaveSingleItem().Key.ShouldBe(key);
        own.RestoredCheckpoints[partition].ShouldBe(record.Sequence);

        // Only what follows that snapshot is replayed, and an open view hears of what is new here.
        node.Subscriber.GetRecoveryCheckpoint(partition).ShouldBe(other.Store.PartitionStore(partition).Sequence);
        node.Store.CurrentSequence.ShouldBeGreaterThan(seen);
    }

    [Fact]
    public async Task STA_U_071_Changes_collected_before_a_partition_was_loaded_are_not_written_over_the_loaded_state()
    {
        var participant = new TestParticipant();
        var node = new StateFixture(participants: [participant]);
        var (_, devices) = Seed(node, 1);
        await node.RecoverAsync();
        var partition = Partitioning.Of(devices[0].Id);
        node.Apply(node.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("open")));
        participant.Pending[partition] = [new StateItem("thing", Guid.NewGuid(), partition, "{}"u8.ToArray(), 1)];
        node.Persistence.FailNext = 1000;
        await node.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        node.Persistence.FailNext = 0;

        await node.Recovery.LoadGainedAsync(_all, CancellationToken.None);
        participant.Pending.Clear();
        await node.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        node.Persistence.Items.ShouldNotContain(i => i.Kind == "thing");
        node.Subscriber.GetRecoveryCheckpoint(partition).ShouldBe(0, "nothing is stored: the replay brings the record back");
    }

    [Fact]
    public async Task STA_U_072_Without_the_database_a_gained_partition_continues_from_memory_and_the_registry()
    {
        var node = new StateFixture();
        var (server, devices) = Seed(node, 2);
        await node.RecoverAsync();
        node.Apply(node.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("open")));
        node.Tracker.Unsubscribe();
        node.Registry.DeleteDevice(devices[1].Id);
        var added = TestEntities.Door(serverId: server.Id, locationId: server.LocationId);
        node.Registry.CreateDevice(added);
        node.Persistence.FailReads = true;

        await node.Recovery.LoadGainedAsync(_all, CancellationToken.None);

        node.Store.Get(devices[0].Id.Value).Value.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("open"));
        node.Store.Get(devices[1].Id.Value).IsSuccess.ShouldBeFalse();
        node.Store.Get(added.Id.Value).IsSuccess.ShouldBeTrue();
        node.Subscriber.GetRecoveryCheckpoint(Partitioning.Of(devices[0].Id)).ShouldBe(node.Log[^1].Sequence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task STA_U_073_A_stored_snapshot_that_ends_before_the_log_does_not_replace_newer_memory(bool written)
    {
        var participant = new TestParticipant();
        var node = new StateFixture(participants: [participant]);
        var (_, devices) = Seed(node, 2);
        await node.RecoverAsync();
        var partition = Partitioning.Of(devices[0].Id);
        if (written)
        {
            node.Apply(node.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("closed")));
            await node.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        }

        var stored = node.Snapshotter.Checkpoint(partition);
        var record = node.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("open"));
        node.Apply(record);
        participant.Positions[partition] = new SnapshotPosition(record.Sequence);
        participant.Restored.Clear();
        node.Retention.First = record.Sequence + 1;

        await node.Recovery.LoadGainedAsync([partition], CancellationToken.None);

        node.Store.Get(devices[0].Id.Value).Value.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("open"));
        node.Subscriber.GetRecoveryCheckpoint(partition).ShouldBe(record.Sequence);
        participant.Restored.ShouldBeEmpty();
        node.Snapshotter.Checkpoint(partition).ShouldBe(stored);

        // The next snapshot brings the stored one up to the memory.
        await node.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        node.Snapshotter.Checkpoint(partition).ShouldBe(record.Sequence);
        node.Persistence.Items.ShouldContain(i => i.Key == devices[0].Id.Value);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task STA_U_074_Each_consumer_and_stream_of_a_gained_partition_is_compared_on_its_own(bool system, bool storedNewer)
    {
        var participant = new TestParticipant();
        var node = new StateFixture(participants: [participant]);
        var (_, devices) = Seed(node, 1);
        await node.RecoverAsync();
        var partition = Partitioning.Of(devices[0].Id);
        var record = node.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("closed"));
        node.Apply(record);
        await node.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        participant.Restored.Clear();

        // The state is as stored. The participant is further in one of the streams, or behind the stored one.
        if (storedNewer)
        {
            participant.Positions[partition] = new SnapshotPosition(record.Sequence - 1);
            node.Retention.First = record.Sequence + 10;
        }
        else if (system)
        {
            participant.Positions[partition] = new SnapshotPosition(record.Sequence, 7);
            participant.StoredSystem = 3;
            node.Retention.FirstSystem = 6;
        }
        else
        {
            participant.Positions[partition] = new SnapshotPosition(record.Sequence + 5);
            node.Retention.First = record.Sequence + 3;
        }

        await node.Recovery.LoadGainedAsync([partition], CancellationToken.None);

        participant.Restored.ContainsKey(partition).ShouldBe(storedNewer);
        node.Subscriber.GetRecoveryCheckpoint(partition).ShouldBe(record.Sequence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task STA_U_078_A_stored_position_that_is_not_in_the_log_is_not_waited_for(bool anotherStream)
    {
        var participant = new TestParticipant();
        var node = new StateFixture(participants: [participant]);
        var (_, devices) = Seed(node, 1);
        node.Retention.End = new LogStreamEnd(1, 0);
        await node.RecoverAsync();
        var partition = Partitioning.Of(devices[0].Id);
        var record = node.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("closed"));
        node.Apply(record);
        await node.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        // The log is put back from a backup that ends before the snapshot, or it is a new one.
        node.Retention.End = anotherStream ? new LogStreamEnd(2, record.Sequence + 50) : new LogStreamEnd(1, record.Sequence - 1);
        var restarted = node.Restart([participant]);
        await restarted.Recovery.RestoreAsync(CancellationToken.None);

        var expected = anotherStream ? 0 : record.Sequence - 1;
        restarted.Subscriber.GetRecoveryCheckpoint(partition).ShouldBe(expected);
        participant.Continued[partition].ShouldBe((new SnapshotPosition(expected), true));
        restarted.Store.Get(devices[0].Id.Value).Value.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("closed"));
        restarted.Snapshotter.Pending.ShouldBeTrue();

        (await restarted.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        restarted.Persistence.CheckpointOf("state", partition).ShouldBe(expected);
        restarted.Snapshotter.Pending.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task STA_U_079_A_system_position_past_the_end_is_reset_only_when_the_end_is_known(bool known)
    {
        var participant = new TestParticipant { StoredSystem = 40 };
        var node = new StateFixture(participants: [participant]);
        Seed(node, 1);
        node.Retention.SystemEnd = known ? new LogStreamEnd(7, 12) : null;

        await node.Recovery.RestoreAsync(CancellationToken.None);

        participant.Continued[0].ShouldBe(known ? (new SnapshotPosition(0, 12, 7), true) : (new SnapshotPosition(0, 40), false));
    }

    [Fact]
    public async Task STA_U_083_An_end_that_cannot_be_read_resets_nothing()
    {
        var participant = new TestParticipant { StoredSystem = 40 };
        var node = new StateFixture(participants: [participant]);
        Seed(node, 1);
        node.Retention.FailEnd = true;

        await node.Recovery.RestoreAsync(CancellationToken.None);

        participant.Continued[0].ShouldBe((new SnapshotPosition(0, 40), false));
        node.Snapshotter.Pending.ShouldBeFalse();
    }

    [Fact]
    public async Task STA_U_084_Memory_past_the_end_of_the_log_is_not_kept_for_a_gained_partition()
    {
        var participant = new TestParticipant();
        var node = new StateFixture(participants: [participant]);
        Seed(node, 1);
        node.Retention.End = new LogStreamEnd(1, 0);
        await node.RecoverAsync();
        participant.Restored.Clear();
        participant.Positions[3] = new SnapshotPosition(500);
        node.Retention.End = new LogStreamEnd(2, 20);
        node.Retention.First = 10;

        await node.Recovery.LoadGainedAsync([3], CancellationToken.None);

        participant.Restored.ContainsKey(3).ShouldBeTrue("its records are in a log that is gone");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    public async Task STA_U_097_In_a_restored_log_a_position_goes_on_where_the_stream_is_new(int newFrom)
    {
        var node = new StateFixture();
        var (_, devices) = Seed(node, 1);
        node.Retention.End = new LogStreamEnd(1, 0);
        await node.RecoverAsync();
        var partition = Partitioning.Of(devices[0].Id);
        var record = node.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("closed"));
        node.Apply(record);
        await node.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);

        // New from the record's own number on (it was restored below it), or from well after what the snapshot holds.
        node.Retention.End = new LogStreamEnd(2, record.Sequence + 50) { ResumeFrom = record.Sequence + newFrom };
        var restarted = node.Restart([]);
        await restarted.Recovery.RestoreAsync(CancellationToken.None);

        restarted.Subscriber.GetRecoveryCheckpoint(partition).ShouldBe(newFrom == 0 ? record.Sequence - 1 : record.Sequence);
    }

    [Fact]
    public async Task STA_U_098_A_log_replaced_under_a_running_node_moves_its_positions_and_keeps_the_state()
    {
        var participant = new TestParticipant();
        var node = new StateFixture(participants: [participant]);
        var (_, devices) = Seed(node, 1);
        node.Retention.End = new LogStreamEnd(1, 0);
        await node.RecoverAsync();
        var partition = Partitioning.Of(devices[0].Id);
        var record = node.Records.Property(devices[0].Id, null, TestTypes.Position, WpValue.Enum("closed"));
        node.Apply(record);
        await node.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None);
        participant.Positions[partition] = new SnapshotPosition(record.Sequence);

        node.Recovery.OnLogReplaced(partition, 0, new ReplacedLog(2));

        node.Subscriber.GetRecoveryCheckpoint(partition).ShouldBe(0);
        participant.Continued[partition].ShouldBe((new SnapshotPosition(0), true));
        (await node.Snapshotter.SnapshotAsync(onWorkers: true, CancellationToken.None)).ShouldBeTrue();
        node.Persistence.CheckpointOf("state", partition).ShouldBe(0);
        node.Store.Get(devices[0].Id.Value).Value.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("closed"));
        node.Snapshotter.Pending.ShouldBeFalse();
    }

    private sealed class ReplacedLog(long stream) : IEventLogIdentity
    {
        public IReadOnlyList<LogReplacement> Unacknowledged => [];

        public Task StartWatchingAsync(CancellationToken ct) => Task.CompletedTask;

        public Task StopWatchingAsync() => Task.CompletedTask;

        public int Generation(LogStream name) => 1;

        public long ResumeFrom(LogStream name) => 1;

        public long? Stream(LogStream name) => stream;

        public DateTimeOffset? ReplacedAt(LogStream name) => null;

        public ValueTask<int> CheckAsync(LogStream name, LogAnchor? seen, CancellationToken ct) => ValueTask.FromResult(1);

        public Task<bool> AcknowledgeAsync(string name, int generation, string by, CancellationToken ct) => Task.FromResult(false);
    }

    private static readonly int[] _all = [.. Enumerable.Range(0, Partitioning.PartitionCount)];

    private static (Server Server, List<Device> Devices) Seed(StateFixture fixture, int count)
    {
        fixture.Types.Add(TestTypes.Server());
        fixture.Types.Add(TestTypes.Door());
        var server = TestEntities.Server();
        fixture.Registry.CreateServer(server);
        var devices = new List<Device>();
        for (var i = 0; i < count; i++)
        {
            var device = TestEntities.Door(serverId: server.Id, locationId: server.LocationId);
            fixture.Registry.CreateDevice(device);
            devices.Add(device);
        }

        return (server, devices);
    }

    private static List<string> Normalised(StateFixture fixture, IEnumerable<Guid> ids) =>
        [.. ids.Select(id => DeviceStateJson.ToJson(fixture.Store.Get(id).Value with { UpdatedAt = default }, null))];

    internal sealed class RecordingSink : ILastValueSink
    {
        public List<(Guid Target, PropertyPath Path, WpValue Value, Quality Quality)> Properties { get; } = [];

        public List<(Guid Target, HealthRecordBody Health)> Health { get; } = [];

        public Dictionary<(Guid Target, PropertyPath Path), DateTimeOffset?> Cleared { get; } = [];

        public void SetProperty(Guid target, PropertyPath path, WpValue value, Quality quality, DateTimeOffset? clearedUpTo = null)
        {
            Properties.Add((target, path, value, quality));
            Cleared[(target, path)] = clearedUpTo;
        }

        public void SetHealth(Guid target, HealthRecordBody health) => Health.Add((target, health));
    }
}
