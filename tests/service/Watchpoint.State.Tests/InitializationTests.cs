using Shouldly;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.State.Tests.Support;
using Xunit;

namespace Watchpoint.State.Tests;

public sealed class InitializationTests
{
    [Fact]
    public void STA_U_001_New_device_initialised_unknown()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);

        var state = fixture.Store.Get(device.Id.Value).Value;

        state.Properties[TestTypes.Position].Value.ShouldBeNull();
        state.Health.ShouldBe(HealthState.Unknown);
        state.Summary.State.ShouldBe(OverallState.Unknown);
    }

    [Fact]
    public void STA_U_080_A_value_that_comes_before_the_new_device_is_kept()
    {
        // The registry has the device already and its connection reports: the notice of the new device is still on its way.
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        var work = new QueuedPartitionWork();
        fixture.Tracker.Unsubscribe();
        new MembershipTracker(fixture.Registry, fixture.Store, work, fixture.Time).Subscribe();
        fixture.Registry.CreateDevice(device);

        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open")));
        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("open"));

        work.RunAll();

        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("open"),
            "the pipeline drops the same value from now on as unchanged: it would never come again");
        fixture.Store.Get(new AggregateScope(AggregateScopeKind.Server, device.ServerId.Value)).Total.ShouldBe(1);
    }

    [Fact]
    public void STA_U_081_A_change_right_after_the_creation_does_not_create_the_device_again()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        var work = new QueuedPartitionWork();
        fixture.Tracker.Unsubscribe();
        new MembershipTracker(fixture.Registry, fixture.Store, work, fixture.Time).Subscribe();

        // Both changes are posted before the partition runs the first one.
        fixture.Registry.CreateDevice(device);
        fixture.Registry.UpdateDevice(device with { Enabled = false });
        work.RunNext();
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("open")));
        work.RunAll();

        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("open"));
        fixture.Store.Get(new AggregateScope(AggregateScopeKind.Server, device.ServerId.Value)).Total.ShouldBe(1);
    }

    [Fact]
    public void STA_U_082_Server_health_before_the_new_server_is_kept_and_a_deleted_device_stays_away()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        fixture.Tracker.Unsubscribe();
        var server = TestEntities.Server();
        fixture.Registry.CreateServer(server);
        var deleted = TestEntities.Door();

        fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Online));
        fixture.Apply(fixture.Records.Property(deleted.Id, null, TestTypes.Position, WpValue.Enum("open")));

        fixture.Store.Get(server.Id.Value).Value.Health.Connectivity.ShouldBe(Connectivity.Online);
        fixture.Store.Get(deleted.Id.Value).IsSuccess.ShouldBeFalse("a device the registry does not have gets no state");
    }

    [Fact]
    public void STA_U_002_Default_values_used()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(defaultValue: WpValue.Enum("closed")));
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);

        var state = fixture.Store.Get(device.Id.Value).Value;

        state.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("closed"));
        state.Properties[TestTypes.Position].Quality.ShouldBe(Quality.Uncertain);
    }

    [Fact]
    public void STA_U_015_Deleted_device_removed()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        fixture.Store.Get(device.Id.Value).IsSuccess.ShouldBeTrue();

        fixture.Registry.DeleteDevice(device.Id);

        var result = fixture.Store.Get(device.Id.Value);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe("state.entity.not_found");
    }

    [Fact]
    public void STA_U_016_Type_change_drops_and_initialises_properties()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        fixture.Types.Add(TestTypes.DoorV2DroppingPosition());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        fixture.Store.Get(device.Id.Value).Value.Properties.ShouldContainKey(TestTypes.Position);

        fixture.Registry.UpdateDevice(device with { Type = TestTypes.DoorV2 });

        var state = fixture.Store.Get(device.Id.Value).Value;
        state.Properties.ShouldNotContainKey(TestTypes.Position);
        state.Properties.ShouldContainKey(TestTypes.Locked);
    }

    [Fact]
    public void STA_U_017_Disabled_flag_sets_overall_disabled()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(defaultValue: WpValue.Enum("closed")));
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);

        fixture.Registry.UpdateDevice(device with { Enabled = false });

        var state = fixture.Store.Get(device.Id.Value).Value;
        state.Summary.State.ShouldBe(OverallState.Disabled);
    }

    [Fact]
    public void STA_U_018_Maintenance_flag_sets_overall_maintenance_and_keeps_underlying()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(defaultValue: WpValue.Enum("forced")));
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        fixture.Store.Get(device.Id.Value).Value.Summary.UnderlyingState.ShouldBe(OverallState.Alarm);

        fixture.Registry.UpdateDevice(device with { Maintenance = true });

        var state = fixture.Store.Get(device.Id.Value).Value;
        state.Summary.State.ShouldBe(OverallState.Maintenance);
        state.Summary.UnderlyingState.ShouldBe(OverallState.Alarm);
    }

    /// <summary>Work posted to a partition that is busy: it runs when the test says so.</summary>
    private sealed class QueuedPartitionWork : IPartitionWork
    {
        private readonly Queue<Action> _queue = [];

        public Task RunAsync(int partition, Action work, CancellationToken ct)
        {
            _queue.Enqueue(work);
            return Task.CompletedTask;
        }

        public void RunNext() => _queue.Dequeue()();

        public void RunAll()
        {
            while (_queue.TryDequeue(out var work))
            {
                work();
            }
        }
    }
}
