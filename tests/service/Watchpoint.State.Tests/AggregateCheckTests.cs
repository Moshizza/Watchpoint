using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.State.Tests.Support;
using Xunit;

namespace Watchpoint.State.Tests;

/// <summary>The aggregate consistency check while the partition workers write (spec STA §6.4).</summary>
public sealed class AggregateCheckTests
{
    [Fact]
    public async Task STA_U_058_Check_during_writes_finds_no_drift_and_changes_nothing()
    {
        var (fixture, devices) = Doors(200);
        var alarms = 0;
        // Between two partition visits a door of a visited partition and one of a later partition change state.
        var work = new InterleavedWork(afterVisit: partition =>
        {
            var changed = devices.Where(d => Partitioning.Of(d.Id.Value) == partition).Take(1)
                .Concat(devices.Where(d => Partitioning.Of(d.Id.Value) > partition).Take(1));
            foreach (var device in changed)
            {
                alarms += Force(fixture, device) ? 1 : 0;
            }
        });

        var drifted = await fixture.Store.RunAggregateConsistencyCheckAsync(work, NullLogger.Instance, TestContext.Current.CancellationToken);

        drifted.ShouldBeFalse();
        work.Visited.ShouldBe(Enumerable.Range(0, Partitioning.PartitionCount));
        alarms.ShouldBeGreaterThan(0);
        SiteCounts(fixture).ByState[OverallState.Alarm].ShouldBe(alarms);
        SiteCounts(fixture).Total.ShouldBe(devices.Count);
    }

    [Fact]
    public async Task STA_U_059_Drift_of_a_partition_is_corrected_while_others_keep_changing()
    {
        var (fixture, devices) = Doors(200);
        var broken = devices[0];
        var brokenPartition = Partitioning.Of(broken.Id.Value);
        var other = devices.First(d => Partitioning.Of(d.Id.Value) != brokenPartition);
        // The entity's scopes change without its counters: what a forgotten adjustment would leave behind.
        var store = fixture.Store.PartitionStore(brokenPartition);
        var meta = store.GetMeta(broken.Id.Value)!;
        var lost = meta.Scopes.Single(s => s.Kind == AggregateScopeKind.Server);
        store.SetMeta(broken.Id.Value, meta with { Scopes = [.. meta.Scopes.Where(s => s != lost)] });
        var work = new InterleavedWork(afterVisit: _ => Force(fixture, other));

        var drifted = await fixture.Store.RunAggregateConsistencyCheckAsync(work, NullLogger.Instance, TestContext.Current.CancellationToken);

        drifted.ShouldBeTrue();
        fixture.Store.Get(lost).Total.ShouldBe(devices.Count - 1);
        SiteCounts(fixture).Total.ShouldBe(devices.Count);
        SiteCounts(fixture).ByState[OverallState.Alarm].ShouldBe(1);
        fixture.Store.RunAggregateConsistencyCheck(NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public async Task STA_U_060_Shared_counters_are_judged_only_when_no_partition_changed_them()
    {
        var (fixture, devices) = Doors(10);
        var site = new AggregateScope(AggregateScopeKind.Site, fixture.Registry.Site.Id.Value);
        fixture.Aggregates.Increment(site, OverallState.Alarm);
        var first = Partitioning.Of(devices[0].Id.Value);
        var work = new InterleavedWork(afterVisit: partition =>
        {
            if (partition == first)
            {
                Force(fixture, devices[0]);
            }
        });

        (await fixture.Store.RunAggregateConsistencyCheckAsync(work, NullLogger.Instance, TestContext.Current.CancellationToken)).ShouldBeFalse();
        SiteCounts(fixture).Total.ShouldBe(devices.Count + 1);

        var quiet = new InterleavedWork(afterVisit: _ => { });
        (await fixture.Store.RunAggregateConsistencyCheckAsync(quiet, NullLogger.Instance, TestContext.Current.CancellationToken)).ShouldBeTrue();
        SiteCounts(fixture).Total.ShouldBe(devices.Count);
    }

    [Fact]
    public async Task STA_U_061_A_partition_that_cannot_run_the_check_is_left_out()
    {
        var (fixture, devices) = Doors(10);
        var site = new AggregateScope(AggregateScopeKind.Site, fixture.Registry.Site.Id.Value);
        fixture.Aggregates.Increment(site, OverallState.Alarm);
        var refused = Partitioning.Of(devices[0].Id.Value);
        var work = new InterleavedWork(afterVisit: _ => { }, refuse: refused);

        var drifted = await fixture.Store.RunAggregateConsistencyCheckAsync(work, NullLogger.Instance, TestContext.Current.CancellationToken);

        // Without every partition's contribution the shared counters cannot be judged.
        drifted.ShouldBeFalse();
        work.Visited.Count.ShouldBe(Partitioning.PartitionCount - 1);
        SiteCounts(fixture).Total.ShouldBe(devices.Count + 1);
    }

    [Fact]
    public async Task STA_U_062_The_periodic_job_checks_on_the_partition_workers()
    {
        var (fixture, _) = Doors(1);
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new InterleavedWork(afterVisit: partition =>
        {
            if (partition == Partitioning.PartitionCount - 1)
            {
                all.TrySetResult();
            }
        });
        var options = new StateOptions();
        var time = new TimerSignallingTime();
        using var service = new AggregateConsistencyService(fixture.Store, work, options, time, NullLogger<AggregateConsistencyService>.Instance);
        await service.StartAsync(TestContext.Current.CancellationToken);

        // The job runs on the thread pool: advance only once it waits for the interval.
        await time.TimerCreated.WaitAsync(TestContext.Current.CancellationToken);
        time.Advance(options.ConsistencyCheckInterval);
        await all.Task.WaitAsync(TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);

        work.Visited.Count.ShouldBe(Partitioning.PartitionCount);
    }

    private static (StateFixture Fixture, List<Watchpoint.Registry.Contracts.Device> Devices) Doors(int count)
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var server = Watchpoint.Kernel.Ids.ServerId.New();
        var devices = Enumerable.Range(0, count).Select(_ => TestEntities.Door(serverId: server)).ToList();
        devices.ForEach(d => fixture.Registry.CreateDevice(d));
        return (fixture, devices);
    }

    // Forces the door open unless it already is; returns whether it changed.
    private static bool Force(StateFixture fixture, Watchpoint.Registry.Contracts.Device device)
    {
        if (fixture.Store.Get(device.Id.Value).Value.Summary.State == OverallState.Alarm)
        {
            return false;
        }

        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("forced")));
        return true;
    }

    private static AggregateCounts SiteCounts(StateFixture fixture) =>
        fixture.Store.Get(new AggregateScope(AggregateScopeKind.Site, fixture.Registry.Site.Id.Value));

    private sealed class TimerSignallingTime : FakeTimeProvider
    {
        private readonly TaskCompletionSource _created = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task TimerCreated => _created.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _created.TrySetResult();
            return timer;
        }
    }

    /// <summary>Runs the posted work in place, then what the other workers do meanwhile.</summary>
    private sealed class InterleavedWork(Action<int> afterVisit, int? refuse = null) : IPartitionWork
    {
        public List<int> Visited { get; } = [];

        public Task RunAsync(int partition, Action work, CancellationToken ct)
        {
            if (partition == refuse)
            {
                return Task.FromException(new InvalidOperationException("Partition not owned."));
            }

            work();
            Visited.Add(partition);
            afterVisit(partition);
            return Task.CompletedTask;
        }
    }
}
