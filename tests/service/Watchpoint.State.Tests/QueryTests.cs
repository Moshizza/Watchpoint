using System.Diagnostics;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Tests.Support;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.State.Tests;

public sealed class QueryTests
{
    [Fact]
    public void STA_U_027_GetMany_omits_unknown_ids()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);

        var result = fixture.Store.GetMany([device.Id.Value, Guid.NewGuid()]);

        result.Count.ShouldBe(1);
        result[0].EntityId.ShouldBe(device.Id.Value);
    }

    [Fact]
    public void STA_U_028_Query_by_state()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        for (var i = 0; i < 100; i++)
        {
            var device = TestEntities.Door();
            fixture.Registry.CreateDevice(device);
            fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, i < 5 ? WpValue.Enum("forced") : WpValue.Enum("closed")));
        }

        var page = fixture.Store.Query(new StateQuery(new DeviceQuery(), States: [OverallState.Alarm]), new PageRequest(1000)).Value;

        page.Items.Count.ShouldBe(5);
        page.Items.ShouldAllBe(s => s.Summary.State == OverallState.Alarm);
    }

    [Fact]
    public void STA_U_029_Query_by_property_condition()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var forced = TestEntities.Door();
        var closed = TestEntities.Door();
        fixture.Registry.CreateDevice(forced);
        fixture.Registry.CreateDevice(closed);
        fixture.Apply(fixture.Records.Property(forced.Id, null, TestTypes.Position, WpValue.Enum("forced")));
        fixture.Apply(fixture.Records.Property(closed.Id, null, TestTypes.Position, WpValue.Enum("closed")));

        var page = fixture.Store.Query(new StateQuery(new DeviceQuery(), Where: new PropertyCondition(TestTypes.Position, WpValue.Enum("forced"))), new PageRequest()).Value;

        page.Items.Count.ShouldBe(1);
        page.Items[0].EntityId.ShouldBe(forced.Id.Value);
    }

    [Theory]
    [InlineData("forced")]
    [InlineData("true")]
    [InlineData("7")]
    public void STA_U_107_A_condition_on_a_personal_property_finds_only_devices_the_reader_may_see_it_of(string asked)
    {
        var fixture = new StateFixture();
        var door = TestTypes.Door();
        var personal = door.Events[TestTypes.ForcedEvent] with { PersonalDataFields = [TestTypes.Position.Member.Value] };
        fixture.Types.Add(door with { Events = new Dictionary<EventPath, EventDefinition> { [TestTypes.ForcedEvent] = personal } });
        var mine = TestEntities.Door();
        var other = TestEntities.Door();
        foreach (var device in new[] { mine, other })
        {
            fixture.Registry.CreateDevice(device);
            fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, asked switch { "true" => WpValue.Bool(true), "7" => WpValue.Int(7), _ => WpValue.Enum(asked) }));
        }

        List<Guid> Found(params Guid[] seen)
        {
            var where = StateEndpoints.Condition($"{TestTypes.Position}:{asked}", id => seen.Contains(id) ? null : new PersonalData(fixture.Types));
            return [.. fixture.Store.Query(new StateQuery(new DeviceQuery(), Where: where), new PageRequest()).Value.Items.Select(i => i.EntityId)];
        }

        Found(mine.Id.Value, other.Id.Value).Count.ShouldBe(2);
        Found(mine.Id.Value).ShouldBe([mine.Id.Value]);
        Found().ShouldBeEmpty();
    }

    [Fact]
    public void STA_U_030_Query_invalid_condition()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var unknown = PropertyPath.FromTrusted("nope.bogus");

        var result = fixture.Store.Query(new StateQuery(new DeviceQuery(), Where: new PropertyCondition(unknown, WpValue.Bool(true))), new PageRequest());

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe("state.query.invalid_condition");
    }

    [Fact]
    public void STA_U_031_Query_performance()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(defaultValue: WpValue.Enum("closed")));
        for (var i = 0; i < 50_000; i++)
        {
            fixture.Registry.CreateDevice(TestEntities.Door());
        }

        var query = new StateQuery(new DeviceQuery(), Where: new PropertyCondition(TestTypes.Position, WpValue.Enum("open")));

        // No device is open: the query looks at each of them.
        // The query is measured, not the first call of its path nor a collection left over from creating 50,000 entities.
        _ = fixture.Store.Query(query, new PageRequest()).Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();
        var page = fixture.Store.Query(query, new PageRequest()).Value;
        stopwatch.Stop();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper!.WriteLine($"STA-U-031: {allocated} bytes, {stopwatch.Elapsed.TotalMilliseconds:F1} ms");

        // The memory a query takes is the same on every machine (about 5 KB, whatever the number of entities); its time is not (TST §4.7).
        page.Items.ShouldBeEmpty();
        allocated.ShouldBeLessThan(50_000L, "bytes allocated by the query: less than one for each entity");
        if (Environment.GetEnvironmentVariable(TimingLimits.StrictVariable) == "1")
        {
            stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromMilliseconds(20));
        }
    }

    [Fact]
    public void STA_U_102_A_query_asks_the_registry_only_about_the_devices_whose_state_matches()
    {
        var (fixture, devices) = Site(3_000, forced: i => i % 1_000 == 0);

        int Read(StateQuery query, int expected)
        {
            var before = fixture.Registry.DevicesRead;
            fixture.Store.Query(query, new PageRequest()).Value.Items.Count.ShouldBe(expected);
            return fixture.Registry.DevicesRead - before;
        }

        Read(new StateQuery(new DeviceQuery(), Where: Position("open")), 0).ShouldBe(0);
        Read(new StateQuery(new DeviceQuery(), States: [OverallState.Fault]), 0).ShouldBe(0);
        Read(new StateQuery(new DeviceQuery(), Where: Position("forced")), 3).ShouldBe(3);
        Read(new StateQuery(new DeviceQuery(Within: new HashSet<DeviceId> { devices[1].Id }), States: [OverallState.Alarm]), 0).ShouldBe(3);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(999)]
    [InlineData(1_000)]
    [InlineData(1_001)]
    [InlineData(2_500)]
    public void STA_U_103_A_query_shows_what_matches_and_may_be_seen_however_many_match(int forced)
    {
        var (fixture, devices) = Site(2_500, i => i < forced);

        // A server in the same state is no device.
        fixture.Types.Add(TestTypes.Door(@ref: TestTypes.ServerType));
        var server = TestEntities.Server();
        fixture.Registry.CreateServer(server);
        fixture.Apply(fixture.Records.Property(null, server.Id, TestTypes.Position, WpValue.Enum("forced")));
        fixture.Store.Get(server.Id.Value).Value.Summary.State.ShouldBe(OverallState.Alarm);
        var seen = devices.Where((_, i) => i % 3 != 0).Select(d => d.Id).ToHashSet();
        var location = devices[1].LocationId;

        Check(new DeviceQuery(), _ => true);
        Check(new DeviceQuery(Within: seen), d => seen.Contains(d.Id));
        Check(new DeviceQuery(Within: new HashSet<DeviceId>()), _ => false);
        Check(new DeviceQuery(Within: seen, LocationsSubtree: [location]), d => seen.Contains(d.Id) && d.LocationId == location);
        Check(new DeviceQuery(Within: seen, Ids: [devices[0].Id, devices[1].Id]), d => d == devices[1]);

        void Check(DeviceQuery query, Func<Device, bool> shown)
        {
            var expected = devices.Where((d, i) => i < forced && shown(d)).Select(d => d.Id.Value).Order().ToList();
            Pages(new StateQuery(query, Where: Position("forced"))).ShouldBe(expected);
            Pages(new StateQuery(query, States: [OverallState.Alarm])).ShouldBe(expected);
            Pages(new StateQuery(query, States: [OverallState.Alarm], Where: Position("closed"))).ShouldBeEmpty();
            Pages(new StateQuery(query)).ShouldBe(devices.Where(shown).Select(d => d.Id.Value).Order());
        }

        List<Guid> Pages(StateQuery query)
        {
            var ids = new List<Guid>();
            for (var page = new PageRequest(400); ;)
            {
                var read = fixture.Store.Query(query, page).Value;
                ids.AddRange(read.Items.Select(s => s.EntityId));
                if (read.NextCursor is not { } next)
                {
                    return ids;
                }

                page = new PageRequest(400, next);
            }
        }
    }

    private static PropertyCondition Position(string value) => new(TestTypes.Position, WpValue.Enum(value));

    private static (StateFixture Fixture, List<Device> Devices) Site(int count, Func<int, bool> forced)
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door(defaultValue: WpValue.Enum("closed")));
        LocationId[] locations = [LocationId.New(), LocationId.New()];
        var devices = new List<Device>();
        for (var i = 0; i < count; i++)
        {
            var device = TestEntities.Door(locationId: locations[i % 2]);
            devices.Add(device);
            fixture.Registry.CreateDevice(device);
            if (forced(i))
            {
                fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("forced")));
            }
        }

        return (fixture, devices);
    }
}
