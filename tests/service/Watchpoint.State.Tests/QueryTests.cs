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

        // The memory a query takes is the same on every machine (83 bytes for each entity, mostly its id); its time is not (TST §4.7).
        page.Items.ShouldBeEmpty();
        allocated.ShouldBeLessThan(50_000 * 128L, "bytes allocated by the query");
        if (Environment.GetEnvironmentVariable(TimingLimits.StrictVariable) == "1")
        {
            stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromMilliseconds(20));
        }
    }
}
