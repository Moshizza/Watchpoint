using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Tests.Support;
using Xunit;

namespace Watchpoint.State.Tests;

public sealed class TouchAndStaleTests
{
    [Fact]
    public void STA_U_010_Touch_updates_last_seen()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("closed")));
        var partition = Partitioning.Of(device.Id.Value);

        fixture.Time.Advance(TimeSpan.FromMinutes(2));
        var touchTime = fixture.Time.GetUtcNow();
        fixture.Touch(new TouchInfo(device.Id, null, TestTypes.Position, touchTime, touchTime), partition);

        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].LastSeen.ShouldBe(touchTime);
    }

    [Fact]
    public void STA_U_117_Last_changed_moves_with_a_change_and_not_with_a_repeat_or_an_edit()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(staleAfter: TimeSpan.FromMinutes(10)));
        fixture.Types.Add(TestTypes.Server());
        var server = TestEntities.Server();
        fixture.Registry.CreateServer(server);
        var device = TestEntities.Door(serverId: server.Id);
        fixture.Registry.CreateDevice(device);
        var partition = Partitioning.Of(device.Id.Value);

        Moves(() => fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("closed")))).ShouldBeTrue("a value");
        Moves(() => fixture.Apply(fixture.Records.Health(device.Id, null, Connectivity.Online))).ShouldBeTrue("the health");
        Moves(() => Touch(TestTypes.Position)).ShouldBeFalse("the same value again");
        Moves(() => Touch(null)).ShouldBeFalse("the same health again");
        Moves(() => fixture.Registry.UpdateDevice(device with { VendorName = "Another name", LocationId = LocationId.New() })).ShouldBeFalse("another name and place");
        Moves(() => fixture.Registry.UpdateDevice(device with { Maintenance = true })).ShouldBeTrue("into maintenance");
        Moves(() => fixture.Registry.UpdateDevice(device)).ShouldBeTrue("out of maintenance");
        Moves(() => fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Offline))).ShouldBeTrue("its server goes");
        Moves(() => fixture.Apply(fixture.Records.Health(null, server.Id, Connectivity.Online))).ShouldBeTrue("its server returns");
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        Moves(() => fixture.Tick(partition)).ShouldBeTrue("nothing heard for too long");
        Moves(() => Touch(TestTypes.Position)).ShouldBeTrue("heard again");

        void Touch(PropertyPath? path) => fixture.Touch(new TouchInfo(device.Id, null, path, fixture.Time.GetUtcNow(), null), partition);

        bool Moves(Action action)
        {
            var before = fixture.Store.Get(device.Id.Value).Value.UpdatedAt;
            fixture.Time.Advance(TimeSpan.FromSeconds(1));
            action();
            var after = fixture.Store.Get(device.Id.Value).Value.UpdatedAt;
            after.ShouldBeOneOf(before, fixture.Time.GetUtcNow());
            return after != before;
        }
    }

    [Fact]
    public void STA_U_011_Staleness_after_stale_after()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(staleAfter: TimeSpan.FromMinutes(10)));
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        var partition = Partitioning.Of(device.Id.Value);
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("closed")));
        using var listener = fixture.Fanout.Subscribe("test", 100);

        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        fixture.Tick(partition);

        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Quality.ShouldBe(Quality.Stale);
        listener.Changes.TryRead(out _).ShouldBeTrue();
    }

    [Fact]
    public void STA_U_012_Touch_restores_from_stale()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(staleAfter: TimeSpan.FromMinutes(10)));
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        var partition = Partitioning.Of(device.Id.Value);
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("closed")));
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        fixture.Tick(partition);
        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Quality.ShouldBe(Quality.Stale);

        var touchTime = fixture.Time.GetUtcNow();
        fixture.Touch(new TouchInfo(device.Id, null, TestTypes.Position, touchTime, touchTime), partition);

        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Quality.ShouldBe(Quality.Good);
    }

    [Fact]
    public void STA_U_088_A_new_value_replaces_the_quality_from_before_the_staleness()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(staleAfter: TimeSpan.FromMinutes(10)));
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        var partition = Partitioning.Of(device.Id.Value);
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("closed")));
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        fixture.Tick(partition);

        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("closed"), Quality.Uncertain));
        var touchTime = fixture.Time.GetUtcNow();
        fixture.Touch(new TouchInfo(device.Id, null, TestTypes.Position, touchTime, touchTime), partition);

        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Quality.ShouldBe(Quality.Uncertain);
    }

    [Fact]
    public void STA_U_013_Stale_tracker_rescheduled_on_refresh()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(staleAfter: TimeSpan.FromMinutes(10)));
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        var partition = Partitioning.Of(device.Id.Value);
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("closed")));

        fixture.Time.Advance(TimeSpan.FromMinutes(9));
        var touchTime = fixture.Time.GetUtcNow();
        fixture.Touch(new TouchInfo(device.Id, null, TestTypes.Position, touchTime, touchTime), partition);

        fixture.Time.Advance(TimeSpan.FromMinutes(2)); // total 11 minutes since the original record
        fixture.Tick(partition);
        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Quality.ShouldBe(Quality.Good);

        fixture.Time.Advance(TimeSpan.FromMinutes(8)); // total 19 minutes since the original record
        fixture.Tick(partition);
        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Quality.ShouldBe(Quality.Stale);
    }
}
