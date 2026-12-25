using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>The partitions of the other nodes on this one (spec PIP §7.5): node B shows what node A writes.</summary>
public sealed class FollowedPartitionTests : IAsyncLifetime
{
    private readonly TestWorkOwnership _ownsA = new();
    private readonly TestWorkOwnership _ownsB = new();
    private readonly RecordingFollower _view = new();
    private readonly RecordingFollower _state = new() { KeepsPosition = true };
    private readonly IngestHarness _a;
    private readonly IngestHarness _b;
    private readonly int _p;
    private readonly int _q;
    private readonly DeviceId _doorQ;

    public FollowedPartitionTests()
    {
        _a = new IngestHarness(null, null, false, _ownsA);
        _b = new IngestHarness(null, null, false, _ownsB, _a, null, _view, _state);
        _p = Partitioning.Of(_a.Door);
        _q = (_p + 1) % Partitioning.PartitionCount;
        _doorQ = _a.AddDoor(2, _q);
        _b.AddDoor(2, _q);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _b.DisposeAsync();
        await _a.DisposeAsync();
    }

    [Fact]
    public async Task PIP_U_087_A_node_shows_the_records_of_every_partition_each_once_and_in_order()
    {
        await StartAsync();
        for (var i = 0; i < 6; i++)
        {
            await WriteAsync(_a, _a.Door, i);
            await WriteAsync(_a, _doorQ, i);
        }

        await SeenAsync(24);
        foreach (var follower in new[] { _view, _state })
        {
            follower.Sequences(_p).ShouldBe(InTheLog(_p));
            follower.Sequences(_q).ShouldBe(InTheLog(_q));
            follower.Recovering.ShouldBeEmpty("all of it happened after the start");
        }

        // Its own partitions come from their worker, not from the log.
        _ownsB.Gain(_q, 9);
        _ownsA.Lose(_q);
        await _b.Router.OwnershipChangesApplied();
        await WriteAsync(_b, _doorQ, 8);
        await WriteAsync(_a, _a.Door, 8);
        await SeenAsync(28);
        _view.Sequences(_q).ShouldBe(InTheLog(_q));
        _view.FromWorker.ShouldBe(InTheLog(_q)[^2..]);
    }

    [Fact]
    public async Task PIP_U_124_A_node_that_shows_a_partition_waits_for_an_unknown_device_too_and_compares_before_it_takes_the_partition_over()
    {
        await StartAsync();
        await WriteAsync(_a, _a.Door, 0);
        await SeenAsync(2);
        var compared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _b.CatchUp.Compare = () => compared.Task;
        _b.CatchUp.HasOtherNodes = true;
        lock (_b.Unknown)
        {
            _b.Unknown.Add(_a.Door.Value);
        }

        // The device is not known on B: its record waits, the one of the other partition is shown.
        await WriteAsync(_a, _a.Door, 1);
        await WriteAsync(_a, _doorQ, 1);
        await PumpUntilAsync(() => _b.Aside.Any(_p) && _view.Sequences(_q).Count == InTheLog(_q).Count);
        _view.Sequences(_p).ShouldBe(InTheLog(_p)[..^2]);
        lock (_b.Unknown)
        {
            _b.Unknown.Clear();
        }

        compared.SetResult();
        await PumpUntilAsync(() => _view.Sequences(_p).Count == InTheLog(_p).Count);
        _view.Sequences(_p).ShouldBe(InTheLog(_p));
        _b.Aside.Count.ShouldBe(0);

        // Before B reads the partition again to run it, its registry is compared.
        var calls = _b.CatchUp.Calls;
        _ownsB.Gain(_p, 9);
        _ownsA.Lose(_p);
        await _b.Router.OwnershipChangesApplied();
        _b.CatchUp.Calls.ShouldBeGreaterThan(calls);
        await WriteAsync(_b, _a.Door, 2);
        _view.Sequences(_p).ShouldBe(InTheLog(_p));
    }

    [Theory]
    [InlineData("memory kept")]
    [InlineData("older snapshot loaded")]
    [InlineData("snapshot of a node that knew the device loaded")]
    public async Task PIP_U_125_What_waits_when_its_partition_is_lost_and_gained_again_reaches_every_subscriber_once(string gain)
    {
        var fresh = _b.AddDoor(77, _p);
        _b.Unknown.Add(fresh.Value);
        _ownsB.Gain(_p, 1);
        await _a.StartAsync();
        await _b.StartAsync();
        await PumpUntilAsync(() => _view.Following.Count > 0);
        _b.CatchUp.HasOtherNodes = true;
        _b.CatchUp.Compare = () => Task.FromException(new InvalidOperationException("no database"));
        await WriteAsync(_b, _a.Door, 0);
        var before = _state.Positions[_p];

        // One waits in the middle, which the position of the state goes past, and one at the end, which it does not.
        await WriteAsync(_b, fresh, 0);
        await WriteAsync(_b, _a.Door, 1);
        await WriteAsync(_b, fresh, 1);
        _b.Aside.Count.ShouldBe(4);

        _ownsB.Lose(_p);
        await _b.Router.OwnershipChangesApplied();
        await RunAsync(_ => { });
        _view.Sequences(_p).Count.ShouldBe(4);
        _state.Sequences(_p).Count.ShouldBe(4, "read again from the log, and still waiting here");

        // The database does not answer and the memory stays; or a stored snapshot replaces it: it ends before what waits, or has it already.
        var stored = gain.StartsWith("older", StringComparison.Ordinal) ? before : InTheLog(_p)[^1];
        var has = InTheLog(_p).Except(_state.Sequences(_p)).ToList();
        _state.Gained = gain == "memory kept"
            ? null
            : () =>
            {
                _state.Forget(_p, stored);
                _b.Aside.Loaded(_p);
            };
        _ownsB.Gain(_p, 9);
        await _b.Router.OwnershipChangesApplied();
        lock (_b.Unknown)
        {
            _b.Unknown.Clear();
        }

        _b.CatchUp.Compare = () => Task.CompletedTask;
        await PumpUntilAsync(() => _b.Aside.Count == 0);
        await WriteAsync(_b, fresh, 2);
        await PumpUntilAsync(() => _view.Last == InTheLog(_p)[^1] && _state.Last == InTheLog(_p)[^1]);
        _view.Sequences(_p).Order().ShouldBe(InTheLog(_p));
        _state.Sequences(_p).Order().ShouldBe(gain.StartsWith("snapshot", StringComparison.Ordinal) ? InTheLog(_p).Except(has) : InTheLog(_p));
    }

    [Fact]
    public async Task PIP_U_088_A_partition_that_comes_and_goes_loses_nothing_and_doubles_nothing()
    {
        await StartAsync();
        for (var round = 0; round < 8; round++)
        {
            await WriteAsync(_a, _doorQ, 2 * round);

            // B gains it before it has looked at the log again: the record above must still reach the view.
            _ownsA.Lose(_q);
            _ownsB.Gain(_q, (ulong)(10 + (2 * round)));
            await _a.Router.OwnershipChangesApplied();
            await _b.Router.OwnershipChangesApplied();
            await WriteAsync(_b, _doorQ, (2 * round) + 1);

            _ownsB.Lose(_q);
            _ownsA.Gain(_q, (ulong)(11 + (2 * round)));
            await _b.Router.OwnershipChangesApplied();
            await _a.Router.OwnershipChangesApplied();
        }

        await SeenAsync(32);
        _view.Sequences(_q).ShouldBe(InTheLog(_q));
        _state.Sequences(_q).ShouldBe(InTheLog(_q));
    }

    [Fact]
    public async Task PIP_U_089_What_is_older_than_the_node_completes_its_state_but_is_no_news()
    {
        _ownsA.Gain(_p, 1);
        _ownsA.Gain(_q, 2);
        await _a.StartAsync();
        for (var i = 0; i < 4; i++)
        {
            await WriteAsync(_a, _a.Door, i);
        }

        _state.Positions[_p] = InTheLog(_p)[1];
        await _b.StartAsync();
        await PumpUntilAsync(() => _state.Following.Count > 0);
        _state.Sequences(_p).ShouldBe(InTheLog(_p).Skip(2));
        _state.Recovering.ShouldBe(InTheLog(_p).Skip(2));
        _state.Following.Order().ShouldBe(Enumerable.Range(0, Partitioning.PartitionCount));
        _view.Sequences(_p).ShouldBeEmpty();

        await WriteAsync(_a, _a.Door, 5);
        await SeenAsync(1);
        _view.Recovering.ShouldBeEmpty();
        _state.Recovering.Count.ShouldBe(6);
    }

    [Fact]
    public async Task PIP_U_090_Work_for_what_a_node_shows_runs_wherever_the_partition_is_and_waits_while_it_moves()
    {
        await StartAsync();
        var emitted = _b.Records().Count;
        await RunAsync(context => context.Emit(_a.Log.Envelope(1, _doorQ)));
        _b.Records().Count.ShouldBe(emitted, "nothing is written for another node's partition");
        await Should.ThrowAsync<PipelineException>(() => _b.Router.PostAsync(_q, _ => ValueTask.CompletedTask, Ct).AsTask());

        // While B takes the partition over, the work waits; then it runs on the worker.
        var loading = new TaskCompletionSource();
        _view.Loading = loading.Task;
        _ownsA.Lose(_q);
        _ownsB.Gain(_q, 9);
        await Eventually.UntilAsync(() => _view.LoadingStarted, ct: Ct);
        var waiting = RunAsync(_ => _b.Router.RunningWorker(_q).ShouldNotBeNull());
        (await _b.Router.Follower!.TryPostAsync(_q, _ => ValueTask.CompletedTask)).ShouldBeFalse();
        waiting.IsCompleted.ShouldBeFalse();
        loading.SetResult();
        await waiting;

        _ownsB.Lose(_q);
        await _b.Router.OwnershipChangesApplied();
        await RunAsync(_ => _b.Router.RunningWorker(_q).ShouldBeNull());
        await _b.Router.StopAsync(Ct);
        await Should.ThrowAsync<PipelineException>(() => RunAsync(_ => { }));
    }

    [Fact]
    public async Task PIP_U_091_When_the_log_does_not_answer_the_view_is_late_but_complete()
    {
        await StartAsync();
        await WriteAsync(_a, _a.Door, 0);
        await SeenAsync(1);
        _a.Log.Broker.StateUnavailable = true;
        await PumpUntilAsync(() => _b.Logs.Entries.Any(e => e.EventId == 1675), TimeSpan.FromHours(1));
        await _a.Log.Writer.AppendAsync([.. Enumerable.Range(1, 3).Select(i => _a.Log.Envelope(i, _a.Door))], Ct);
        _view.Sequences(_p).Count.ShouldBe(2);
        _a.Log.Broker.StateUnavailable = false;
        await SeenAsync(5);
        _view.Sequences(_p).ShouldBe(InTheLog(_p));
    }

    [Fact]
    public async Task PIP_U_092_A_single_node_follows_nothing()
    {
        var view = new RecordingFollower();
        await using var single = new IngestHarness(null, view);
        await single.StartAsync();
        single.Router.Follower.ShouldBeNull();
        (await single.IngestAsync(single.PositionOf(single.Door, "open"))).Accepted.ShouldBe(1);
        single.Time.Advance(TimeSpan.FromSeconds(1));
        await single.Router.PostLocalAsync(Partitioning.Of(single.Door), _ => ValueTask.CompletedTask, Ct);
        view.FromWorker.Count.ShouldBe(1);
        view.Sequences(Partitioning.Of(single.Door)).Count.ShouldBe(1);
        view.Following.ShouldBeEmpty();
    }

    /// <summary>A has both partitions, B none; both run.</summary>
    private async Task StartAsync()
    {
        _ownsA.Gain(_p, 1);
        _ownsA.Gain(_q, 2);
        await _a.StartAsync();
        await _b.StartAsync();
        await PumpUntilAsync(() => _view.Following.Count > 0);
    }

    [Fact]
    public async Task PIP_U_099_Time_passes_for_the_followed_partitions_only()
    {
        await StartAsync();
        _ownsA.Lose(_q);
        _ownsB.Gain(_q, 9);
        await _b.Router.OwnershipChangesApplied();
        await RunAsync(_ => { });
        _view.Ticked.Clear();
        _view.Emitted = p => _a.Log.Envelope(1, p == _p ? _a.Door : _a.AddDoor(100 + p, p));
        await PumpUntilAsync(() => _view.Ticked.Count > Partitioning.PartitionCount);
        _view.Ticked.Distinct().Order().ShouldBe(Enumerable.Range(0, Partitioning.PartitionCount).Where(p => p != _q));
        _b.Records().ShouldBeEmpty("a tick of a followed partition writes nothing");
    }

    [Fact]
    public async Task PIP_U_100_What_a_follower_shows_and_what_a_recovery_replays_can_be_different_positions()
    {
        await StartAsync();
        _state.RecoversFrom = 0; // a part of its state is not kept up to date while it follows
        for (var i = 0; i < 4; i++)
        {
            await WriteAsync(_a, _doorQ, i);
        }

        await SeenAsync(8);
        _state.Sequences(_q).ShouldBe(InTheLog(_q), "each record once");
        _ownsA.Lose(_q);
        _ownsB.Gain(_q, 9);
        await _b.Router.OwnershipChangesApplied();
        await RunAsync(_ => { });
        _state.FromWorker.ShouldBe(InTheLog(_q), "the recovery starts at the older position");
        _state.Recovering.ShouldBe(InTheLog(_q));
        _state.Sequences(_q).Count.ShouldBe(2 * InTheLog(_q).Count, "followed once, replayed once");
    }

    [Fact]
    public async Task PIP_U_102_Followed_partitions_of_a_restored_log_start_again_and_show_only_what_is_new()
    {
        await StartAsync();
        await WriteAsync(_a, _doorQ, 0);
        _a.Time.Advance(TimeSpan.FromMinutes(1));
        await SeenAsync(2);
        var shown = InTheLog(_q);
        var backup = _b.Log.Broker.Take(_b.Log.LogStreamName);
        for (var i = 1; i < 4; i++)
        {
            await WriteAsync(_a, _doorQ, i);
        }

        await SeenAsync(8);
        await _b.Watcher.CheckAllAsync(Ct);
        var before = InTheLog(_q);
        var seen = _view.Sequences(_q).Count;

        _b.Log.Broker.Restore(backup);
        _a.Time.Advance(TimeSpan.FromMinutes(1));
        await _b.Watcher.CheckAllAsync(Ct);
        await PumpUntilAsync(() => _state.Replaced.ContainsKey(_q));
        await WriteAsync(_a, _doorQ, 4);
        await PumpUntilAsync(() => _view.Sequences(_q).Count == seen + 2);

        // The two records that were in the restored stream are not handed out again; the new ones take their place in it.
        InTheLog(_q)[..shown.Count].ShouldBe(shown);
        _view.Sequences(_q)[seen..].ShouldBe(InTheLog(_q)[shown.Count..]);
        _view.Sequences(_q)[seen..].ShouldAllBe(s => before.Contains(s), "the numbers were in use before: a follower by number would drop them");
        _state.Replaced[_q].ShouldBe(shown[^1]);
    }

    private static async Task WriteAsync(IngestHarness node, DeviceId door, int n) =>
        (await node.IngestAsync(node.PositionOf(door, n % 2 == 0 ? "open" : "closed"), node.Event(door)).WaitAsync(TestTimeouts.Default, Ct)).Rejected.ShouldBeEmpty();

    private Task RunAsync(Action<PartitionContext> work) =>
        _b.Router.PostLocalAsync(
            _q,
            context =>
            {
                work(context);
                return ValueTask.CompletedTask;
            },
            Ct).AsTask().WaitAsync(TestTimeouts.Default, Ct);

    /// <summary>Waits until the view has at least this many records and the last one of the log.</summary>
    private Task SeenAsync(int records) => PumpUntilAsync(() => _view.Count >= records && _view.Last == _b.Records()[^1].Sequence);

    private Task PumpUntilAsync(Func<bool> condition, TimeSpan? step = null) => Eventually.UntilAsync(
        () =>
        {
            _b.Time.Advance(step ?? TimeSpan.FromMilliseconds(50));
            return condition();
        },
        ct: Ct);

    private List<long> InTheLog(int partition) => [.. _b.Records().Where(r => r.Envelope.P == partition).Select(r => r.Sequence)];

    /// <summary>Records what it is given; with <see cref="KeepsPosition"/> like the state module, without like a live view.</summary>
    private sealed class RecordingFollower : IPartitionFollower
    {
        private readonly Lock _gate = new();
        private readonly List<(int Partition, long Sequence, bool Recovering, bool Worker)> _records = [];
        private readonly List<int> _following = [];

        public bool KeepsPosition { get; init; }

        public Dictionary<int, long> Positions { get; } = [];

        public System.Collections.Concurrent.ConcurrentDictionary<int, long> Replaced { get; } = new();

        public void OnLogReplaced(int partition, long position)
        {
            Positions.Remove(partition);
            Replaced[partition] = position;
        }

        public Task? Loading { get; set; }

        /// <summary>What the load of a gained partition does.</summary>
        public Action? Gained { get; set; }

        /// <summary>An older snapshot replaces what it has after a position.</summary>
        public void Forget(int partition, long position)
        {
            lock (_gate)
            {
                _records.RemoveAll(r => r.Partition == partition && r.Sequence > position);
                Positions[partition] = position;
            }
        }

        public bool LoadingStarted { get; private set; }

        public int Order => KeepsPosition ? 100 : 400;

        public string Name => KeepsPosition ? "state" : "view";

        public int Count => Read(r => r.Count);

        public long Last => Read(r => r.Count == 0 ? 0 : r.Max(x => x.Sequence));

        public List<long> Recovering => Read(r => r.Where(x => x.Recovering).Select(x => x.Sequence).ToList());

        public List<long> FromWorker => Read(r => r.Where(x => x.Worker).Select(x => x.Sequence).ToList());

        public List<int> Following => Read(_ => _following.ToList());

        public List<long> Sequences(int partition) => Read(r => r.Where(x => x.Partition == partition).Select(x => x.Sequence).ToList());

        public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records) => Add(context, records, true);

        public void OnFollowed(PartitionContext context, IReadOnlyList<LogRecord> records) => Add(context, records, false);

        public void OnFollowing(IReadOnlyCollection<int> partitions)
        {
            lock (_gate)
            {
                _following.AddRange(partitions);
            }
        }

        /// <summary>Where a recovery starts, when it is not the position shown.</summary>
        public long? RecoversFrom { get; set; }

        public System.Collections.Concurrent.ConcurrentBag<int> Ticked { get; } = [];

        /// <summary>A record this subscriber tries to write at each tick.</summary>
        public Func<int, LogEnvelope>? Emitted { get; set; }

        public long? GetRecoveryCheckpoint(int partition) => RecoversFrom ?? GetFollowedPosition(partition);

        public long? GetFollowedPosition(int partition) => KeepsPosition ? Read(_ => Positions.GetValueOrDefault(partition)) : null;

        public void OnFollowedTick(PartitionContext context)
        {
            Ticked.Add(context.Partition);
            if (Emitted is { } emitted)
            {
                context.Emit(emitted(context.Partition));
            }
        }

        public async ValueTask OnPartitionsGainedAsync(IReadOnlyCollection<int> partitions, CancellationToken ct)
        {
            LoadingStarted = true;
            Gained?.Invoke();
            if (Loading is { } loading)
            {
                await loading;
            }
        }

        private void Add(PartitionContext context, IReadOnlyList<LogRecord> records, bool worker)
        {
            lock (_gate)
            {
                _records.AddRange(records.Select(r => (context.Partition, r.Sequence, context.IsRecovering, worker)));
                Positions[context.Partition] = Math.Max(Positions.GetValueOrDefault(context.Partition), records[^1].Sequence);
            }
        }

        private T Read<T>(Func<List<(int Partition, long Sequence, bool Recovering, bool Worker)>, T> read)
        {
            lock (_gate)
            {
                return read(_records);
            }
        }
    }
}
