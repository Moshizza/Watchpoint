using Shouldly;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Tests.Support;
using Xunit;

namespace Watchpoint.State.Tests;

/// <summary>What a node shows of the partitions of the others (spec STA §8.4).</summary>
public sealed class FollowingTests
{
    private static readonly TimeSpan _staleAfter = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task STA_U_085_Only_the_owner_of_a_partition_marks_its_values_stale()
    {
        var (fixture, device, partition) = await StartAsync();
        fixture.Subscriber.OnFollowing([partition]);
        fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("closed")));

        // The owner sees the value come in unchanged, this node does not: it says nothing.
        fixture.Time.Advance(_staleAfter + TimeSpan.FromSeconds(1));
        fixture.Tick(partition);
        QualityOf(fixture, device).ShouldBe(Quality.Good);

        // It takes the partition over: from now on it is the one that knows.
        fixture.Gain([partition]);
        fixture.Tick(partition);
        QualityOf(fixture, device).ShouldBe(Quality.Stale);
    }

    [Fact]
    public async Task STA_U_086_Followed_partitions_catch_up_with_the_registry_and_complete_the_recovery()
    {
        var (fixture, device, partition) = await StartAsync();
        fixture.Tracker.Unsubscribe();
        var added = TestEntities.Door();
        while (Partitioning.Of(added.Id.Value) != partition)
        {
            added = TestEntities.Door();
        }

        fixture.Registry.CreateDevice(added);
        fixture.Registry.DeleteDevice(device.Id);
        fixture.Store.HasEntity(added.Id.Value).ShouldBeFalse();

        fixture.Subscriber.OnFollowing([partition]);

        fixture.Store.HasEntity(added.Id.Value).ShouldBeTrue();
        fixture.Store.HasEntity(device.Id.Value).ShouldBeFalse();
    }

    [Fact]
    public async Task STA_U_087_A_node_with_a_part_of_the_partitions_is_ready_when_it_follows_the_others()
    {
        var fixture = new StateFixture();
        await fixture.Recovery.RestoreAsync(TestContext.Current.CancellationToken);
        for (var p = 0; p < 20; p++)
        {
            fixture.Subscriber.OnRecoveryCompleted(p, 0);
        }

        fixture.Recovery.Recovered.ShouldBeFalse();
        fixture.Subscriber.OnFollowing([.. Enumerable.Range(20, Partitioning.PartitionCount - 20)]);
        fixture.Recovery.Recovered.ShouldBeTrue();
    }

    private static Quality QualityOf(StateFixture fixture, Device device) =>
        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Quality;

    private static async Task<(StateFixture Fixture, Device Device, int Partition)> StartAsync()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(_staleAfter));
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        await fixture.RecoverAsync();
        return (fixture, device, Partitioning.Of(device.Id.Value));
    }
}
