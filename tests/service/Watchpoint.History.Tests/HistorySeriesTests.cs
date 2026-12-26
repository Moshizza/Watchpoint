using Watchpoint.Api.Contracts;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Privacy;
using Watchpoint.History.Internal.Queries;
using Watchpoint.History.Tests.Fakes;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Model.Contracts;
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

    private sealed class World : IDisposable
    {
        private readonly HistoryHarness _h = new(null,
            (Kept, new HistoryPolicy("onChange")), ("analog.off", new HistoryPolicy("none")),
            ("credential.last", new HistoryPolicy("onChange")));

        public World()
        {
            Reader = new HistorySeriesReader(History, new SeriesRegistry(), _h.Catalog, _h.Policies, new PersonalFields(_h.Catalog), _h.Settings, _h.Time);
            User = new SeriesUser(HistoryHarness.Door);
        }

        public SeriesHistory History { get; } = new();

        public HistoryHarness Harness => _h;

        public HistorySeriesReader Reader { get; }

        public ICurrentUser User { get; }

        public Task<Result<IReadOnlyList<SeriesLine>>> Read(params (Guid, string)[] items) =>
            Reader.ReadAsync(User, items, At(0), At(10), 60, TestContext.Current.CancellationToken);

        public void Dispose() => _h.Dispose();
    }
}
