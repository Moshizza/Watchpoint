using Watchpoint.Api.Contracts;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Privacy;
using Watchpoint.History.Internal.Queries;
using Watchpoint.History.Tests.Fakes;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.History.Tests;

/// <summary>The series a viewer asks for (spec HIS §7.1, test HIS-U-074…).</summary>
public sealed class HistorySeriesTests
{
    private const string Kept = "analog.value";

    private static DateTimeOffset At(int minutes) => new DateTimeOffset(2026, 1, 5, 7, 0, 0, TimeSpan.Zero).AddMinutes(minutes);

    [Fact(DisplayName = "HIS_U_074: what the reader may not have is 'not found' in its own line, the others come, and nothing is asked for it")]
    public async Task HIS_U_074_per_item()
    {
        using var world = new World();
        var hidden = HistoryHarness.Door2.Value;

        var lines = (await world.Read((HistoryHarness.Door.Value, Kept), (hidden, Kept), (Guid.NewGuid(), Kept),
            (HistoryHarness.Door.Value, "analog.missing"), (HistoryHarness.Door.Value, "analog.off"),
            (HistoryHarness.Door.Value, "credential.last"), (HistoryHarness.Door.Value, "Not A Path"))).ShouldBeSuccess();

        lines.Select(l => l.Points is not null).ShouldBe([true, false, false, false, false, false, false]);
        world.History.Asked.Select(q => q.Device.Value).ShouldBe([HistoryHarness.Door.Value]);
    }

    [Fact(DisplayName = "HIS_U_075: a bucket without a value has no point, never a zero")]
    public async Task HIS_U_075_gaps()
    {
        using var world = new World();
        world.History.Points = [new SeriesPoint(At(0), null, 1, 2, 3, 4), new SeriesPoint(At(1), null, null, null, null, 0), new SeriesPoint(At(2), null, 5, 5, 5, 1)];

        var lines = (await world.Read((HistoryHarness.Door.Value, Kept))).ShouldBeSuccess();

        lines.Single().Points!.Select(p => p.Time).ShouldBe([At(0), At(2)]);
    }

    [Theory(DisplayName = "HIS_U_076: a request beyond a limit is refused as a whole")]
    [InlineData(0, 60, 60, "history.query.invalid")]
    [InlineData(101, 60, 60, "history.query.invalid")]
    [InlineData(1, 60, 0, "history.query.invalid")]
    [InlineData(1, 1001, 60, "history.query.too_many_points")]
    [InlineData(1, -1, 60, "history.query.invalid")]
    [InlineData(1, 527_100, 100_000, "history.query.range_too_large")]
    public async Task HIS_U_076_limits(int items, int minutes, int bucket, string code)
    {
        using var world = new World();
        var wanted = Enumerable.Repeat(((Guid, string))(HistoryHarness.Door.Value, Kept), items).ToArray();

        var read = await world.Reader.ReadAsync(world.User, wanted, At(0), At(0).AddMinutes(minutes), bucket, TestContext.Current.CancellationToken);

        read.ShouldFailWith(code);
        world.History.Asked.ShouldBeEmpty();
    }

    [Fact(DisplayName = "HIS_U_077: at most four series are read at a time, the whole request has one time limit, and a caller that goes away stops it")]
    public async Task HIS_U_077_cost()
    {
        using var world = new World();
        var count = new Lock();
        var running = 0;
        var most = 0;
        var four = new TaskCompletionSource();
        world.History.Before = async ct =>
        {
            int now;
            lock (count)
            {
                now = ++running;
                most = Math.Max(most, now);
            }

            if (now == 4)
            {
                four.TrySetResult();
            }

            try
            {
                await new TaskCompletionSource().Task.WaitAsync(ct);
            }
            finally
            {
                lock (count)
                {
                    running--;
                }
            }
        };
        var wanted = Enumerable.Repeat((HistoryHarness.Door.Value, Kept), 60).ToArray();

        var read = world.Read(wanted);
        await four.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        world.History.Asked.Count.ShouldBe(4);
        world.Harness.Time.Advance(world.Harness.Settings.QueryTimeout);

        (await read).ShouldFailWith(HistoryErrors.TimeoutCode);
        most.ShouldBe(4);

        using var gone = new CancellationTokenSource();
        var left = world.Reader.ReadAsync(world.User, wanted, At(0), At(10), 60, gone.Token);
        await gone.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => left);
    }

    [Theory(DisplayName = "HIS_U_078: more than two days are read for ten items at most")]
    [InlineData(100, 2, true)]
    [InlineData(10, 3, true)]
    [InlineData(11, 3, false)]
    public async Task HIS_U_078_items_times_range(int items, int days, bool answered)
    {
        using var world = new World();
        var wanted = Enumerable.Repeat((HistoryHarness.Door.Value, Kept), items).ToArray();

        var read = await world.Reader.ReadAsync(world.User, wanted, At(0).AddDays(-days), At(0), 3600, TestContext.Current.CancellationToken);

        if (answered)
        {
            read.ShouldBeSuccess().Count.ShouldBe(items);
        }
        else
        {
            read.ShouldFailWith(HistoryErrors.RangeTooLargeCode).Args["maxDays"].ShouldBe(2);
        }
    }

    [Fact(DisplayName = "HIS_U_092: carried values: one question for all lines, only of what the reader may have; the gaps of the servers above count; not past now or what is recorded")]
    public async Task HIS_U_092_carried_in_the_answer()
    {
        using var world = new World();
        var door = HistoryHarness.Door.Value;
        world.Harness.Time.GetUtcNow().ShouldBe(At(60));
        world.History.Points = [new SeriesPoint(At(2), null, 7, 7, 7, 1, 7, At(2))];
        world.History.Known = new HistoryKnown(
            [new HistoryEarlierValue(door, Kept, At(-5_000), 5)],
            [new HistoryGap(SeriesRegistry.Above.Value, HistoryGaps.Unreachable, At(3), At(4)), new HistoryGap(Guid.NewGuid(), HistoryGaps.Unreachable, At(0), null)],
            At(6) - world.Harness.Settings.RecordedTolerance);

        var lines = (await world.Read((door, Kept), (HistoryHarness.Door2.Value, Kept), (door, Kept))).ShouldBeSuccess();

        var asked = world.History.KnownAsked.ShouldHaveSingleItem();
        asked.Items.ShouldBe([(door, Kept)]);
        asked.Entities.ShouldBe([door, HistoryHarness.Server.Value, SeriesRegistry.Above.Value, HistoryGaps.Everything], ignoreOrder: true);
        foreach (var line in new[] { lines[0], lines[2] })
        {
            line.Points!.Select(p => (p.Time, p.Avg, p.Carried)).ShouldBe([(At(0), 5, true), (At(1), 5, true), (At(2), 7, false), (At(4), 7, true), (At(5), 7, true)]);
        }

        lines[1].Points.ShouldBeNull();

        // History records now, and the period goes on after now.
        world.History.Known = new HistoryKnown([new HistoryEarlierValue(door, Kept, At(-5_000), 5)], [], At(60));
        world.History.Points = [new SeriesPoint(At(20), null, 7, 7, 7, 1, 7, At(21))];
        (await world.Reader.ReadAsync(world.User, [(door, Kept)], At(0), At(90), 600, TestContext.Current.CancellationToken)).ShouldBeSuccess().Single().Points!
            .Select(p => p.Time).ShouldBe([At(0), At(10), At(20), At(30), At(40), At(50)]);

        // A site that never recorded what is not known says nothing about it.
        world.History.Known = world.History.Known with { RecordedUntil = null };
        (await world.Read((door, Kept))).ShouldBeSuccess().Single().Points!.Select(p => p.Time).ShouldBe([At(20)]);
    }

    [Theory(DisplayName = "HIS_U_098: another reader than the API gets one answer for everything it may not have, and nothing is asked for it")]
    [InlineData(null)]
    [InlineData(60)]
    public async Task HIS_U_098_hidden(int? bucket)
    {
        using var world = new World();
        foreach (var (device, path) in new[]
            { (HistoryHarness.Door2, Kept), (DeviceId.New(), Kept), (HistoryHarness.Door, "analog.missing"), (HistoryHarness.Door, "analog.off"), (HistoryHarness.Door, "credential.last") })
        {
            (await world.ReadOne(device, path, 10, bucket)).ShouldFailWith("history.series.not_found");
        }

        world.History.Asked.ShouldBeEmpty();
        (await world.ReadOne(HistoryHarness.Door, Kept, 10, bucket)).ShouldBeSuccess();
        world.History.Asked.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "HIS_U_099: changes come as they are; more than the limit are refused, not cut off")]
    public async Task HIS_U_099_changes()
    {
        using var world = new World();
        world.History.Points = [.. Enumerable.Range(0, IPropertyHistory.MaxChanges).Select(i => new SeriesPoint(At(0).AddMilliseconds(i), WpValue.Int(i), null, null, null, 1))];
        (await world.ReadOne(HistoryHarness.Door, Kept, 10, null)).ShouldBeSuccess().ShouldBe(world.History.Points);

        world.History.Points = [.. world.History.Points, new SeriesPoint(At(1), WpValue.Int(0), null, null, null, 1)];
        (await world.ReadOne(HistoryHarness.Door, Kept, 10, null)).ShouldFailWith("history.query.too_many_points");

        world.History.Asked.Clear();
        (await world.ReadOne(HistoryHarness.Door, Kept, 0, null)).ShouldFailWith("history.query.invalid");
        (await world.ReadOne(HistoryHarness.Door, Kept, 1_001, 60)).ShouldFailWith("history.query.too_many_points");
        world.History.Asked.ShouldBeEmpty();
    }

    private sealed class World : IDisposable
    {
        private readonly HistoryHarness _h = new(null,
            (Kept, new HistoryPolicy("onChange")), ("analog.off", new HistoryPolicy("none")),
            ("credential.last", new HistoryPolicy("onChange")));

        public World()
        {
            Reader = new HistorySeriesReader(History, History, new SeriesRegistry(), _h.Catalog, _h.Policies, new PersonalFields(_h.Catalog), _h.Settings, _h.Time);
            User = new SeriesUser(HistoryHarness.Door);
        }

        public SeriesHistory History { get; } = new();

        public HistoryHarness Harness => _h;

        public HistorySeriesReader Reader { get; }

        public ICurrentUser User { get; }

        public Task<Result<IReadOnlyList<SeriesLine>>> Read(params (Guid, string)[] items) =>
            Reader.ReadAsync(User, items, At(0), At(10), 60, TestContext.Current.CancellationToken);

        public Task<Result<IReadOnlyList<SeriesPoint>>> ReadOne(DeviceId device, string path, int minutes, int? bucket) => ((IPropertyHistory)Reader).ReadAsync(
            User, new SeriesQuery(device, PropertyPath.FromTrusted(path), At(0), At(minutes), bucket is { } b ? TimeSpan.FromSeconds(b) : null), TestContext.Current.CancellationToken);

        public void Dispose() => _h.Dispose();
    }
}
