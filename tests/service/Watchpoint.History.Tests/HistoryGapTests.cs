using Shouldly;
using Watchpoint.History.Internal.Gaps;
using Watchpoint.History.Tests.Fakes;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.History.Tests;

/// <summary>The times in which a value was not known, as they are recorded (spec HIS §5.1).</summary>
public sealed class HistoryGapTests
{
    private const string Kept = "analog.value";

    private static readonly Guid _door = HistoryHarness.Door.Value;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int minutes) => new DateTimeOffset(2026, 1, 5, 7, 0, 0, TimeSpan.Zero).AddMinutes(minutes);

    [Fact(DisplayName = "HIS_U_088: health and quality become gaps: not reachable (device or server), quality not good, no number, not kept by the policy")]
    public async Task HIS_U_088_records_become_gaps()
    {
        using var h = new HistoryHarness(null, (Kept, new HistoryPolicy("onChange")), ("analog.off", new HistoryPolicy("none")));
        var writer = h.PropertyWriter();

        await writer.WriteAsync(
        [
            Health(h, 1, Connectivity.Online, 0), h.Property(2, Kept, WpValue.Decimal(5), ts: At(0)),
            Health(h, 3, Connectivity.Unknown, 1), Health(h, 4, Connectivity.Offline, 2), Health(h, 5, Connectivity.Degraded, 3),
            h.Property(6, Kept, WpValue.Decimal(5), Quality.Uncertain, ts: At(4)), h.Property(7, Kept, WpValue.Decimal(6), ts: At(5)),
            h.Record(8, RecordKinds.Health, new HealthRecordBody(Connectivity.Unknown, [], null), server: HistoryHarness.Server, ts: At(6)),
            h.Property(9, "analog.off", WpValue.Decimal(1), ts: At(7)), h.Property(10, "analog.off", WpValue.Decimal(2), ts: At(8)),
        ], Ct);

        var first = h.Store.GapWrites.ShouldHaveSingleItem();
        first.Ends.ShouldBeEmpty();
        first.Position.ShouldBe(new HistoryLogPosition(0, 10));
        first.Gaps.ShouldBe(
        [
            new HistoryGap(_door, HistoryGaps.Unreachable, At(1), At(3)),
            new HistoryGap(_door, Kept, At(4), At(5)),
            new HistoryGap(HistoryHarness.Server.Value, HistoryGaps.Unreachable, At(6), null),
            new HistoryGap(_door, "analog.off", At(7), null),
        ], ignoreOrder: true);

        // What lasts is ended by a later batch; nothing is written for what is known already.
        await writer.WriteAsync([Health(h, 11, Connectivity.Online, 9), h.Property(12, "analog.off", WpValue.Decimal(3), ts: At(9)), h.Property(13, Kept, WpValue.Decimal(7), ts: At(9))], Ct);
        h.Store.GapWrites.Count.ShouldBe(1);
        await writer.WriteAsync([h.Record(14, RecordKinds.Health, new HealthRecordBody(Connectivity.Online, [], null), server: HistoryHarness.Server, ts: At(10))], Ct);
        h.Store.GapWrites[1].Ends.ShouldBe([new HistoryGapEnd(HistoryHarness.Server.Value, HistoryGaps.Unreachable, At(10))]);
        h.Store.GapWrites[1].Gaps.ShouldBeEmpty();
    }

    [Fact(DisplayName = "HIS_U_089: a batch that could not be written is judged the same again; records read a second time change nothing; what another node wrote is taken from the database")]
    public async Task HIS_U_089_repeated_and_restarted()
    {
        using var h = new HistoryHarness(null, (Kept, new HistoryPolicy("onChange")));
        h.Store.OpenGaps.Add(new HistoryGap(_door, HistoryGaps.Unreachable, At(-60), null));
        var writer = h.PropertyWriter();
        LogRecord[] batch = [Health(h, 1, Connectivity.Online, 0), h.Property(2, Kept, WpValue.Decimal(5), Quality.Bad, ts: At(1))];

        h.Store.FailNext(1);
        await Should.ThrowAsync<InvalidOperationException>(() => writer.WriteAsync(batch, Ct));
        await writer.WriteAsync(batch, Ct);

        var write = h.Store.GapWrites.ShouldHaveSingleItem();
        write.Ends.ShouldBe([new HistoryGapEnd(_door, HistoryGaps.Unreachable, At(0))]);
        write.Gaps.ShouldBe([new HistoryGap(_door, Kept, At(1), null)]);

        // The door is lost again. A second node reads from before all that, up to the return the first one has not read: only that is new.
        await writer.WriteAsync([Health(h, 3, Connectivity.Unknown, 20)], Ct);
        await h.PropertyWriter().WriteAsync([.. batch, Health(h, 3, Connectivity.Unknown, 20), Health(h, 4, Connectivity.Online, 30)], Ct);
        h.Store.GapWrites.Count.ShouldBe(3);
        h.Store.GapWrites[2].Ends.ShouldBe([new HistoryGapEnd(_door, HistoryGaps.Unreachable, At(30))]);
        h.Store.GapWrites[2].Gaps.ShouldBeEmpty();

        // The first one is slow and still writes what the second one has read: the place in the log has moved on, and there is nothing left to do.
        await writer.WriteAsync([Health(h, 4, Connectivity.Online, 30)], Ct);
        h.Store.GapWrites.Count.ShouldBe(3);

        // The sequences of a replaced log begin again.
        await writer.WriteAsync([Health(h, 1, Connectivity.Offline, 40) with { Generation = 1 }], Ct);
        h.Store.GapWrites[^1].Position.ShouldBe(new HistoryLogPosition(1, 1));
    }

    [Fact(DisplayName = "HIS_U_094: a device that is lost and back all the time has one gap in five minutes at most")]
    public async Task HIS_U_094_flapping()
    {
        using var h = new HistoryHarness();
        await h.PropertyWriter().WriteAsync([.. Enumerable.Range(0, 200).Select(i => h.Record(i + 1, RecordKinds.Health,
            new HealthRecordBody(i % 2 == 0 ? Connectivity.Offline : Connectivity.Online, [], null), HistoryHarness.Door, ts: At(0).AddSeconds(10 * i)))], Ct);

        // 33 minutes of 10 s lost, 10 s back.
        var gaps = h.Store.GapWrites.ShouldHaveSingleItem().Gaps;
        gaps.Count.ShouldBe(7);
        gaps.Zip(gaps.Skip(1)).ShouldAllBe(p => p.Second.Started - p.First.Started >= HistoryGaps.Merged && p.First.Ended < p.Second.Started);
        gaps[^1].Ended.ShouldBe(At(0).AddSeconds(1990));
    }

    [Fact(DisplayName = "HIS_U_090: a disabled device is a gap until it is enabled again; its reports are dropped, so nothing else says so")]
    public async Task HIS_U_090_disabled()
    {
        using var h = new HistoryHarness();
        var other = HistoryHarness.Door2.Value;
        h.Store.OpenGaps.Add(new HistoryGap(other, HistoryGaps.Disabled, At(-60), null));
        var registry = new SeriesRegistry { Revision = 0 };
        var watch = Watch(h, registry);
        var start = h.Time.GetUtcNow();

        // History starts before the registry is loaded: that nothing is disabled in it says nothing.
        await watch.TickAsync(Ct);
        h.Store.GapWrites.ShouldBeEmpty();

        (registry.Revision, registry.Disabled) = (5, [HistoryHarness.Door, HistoryHarness.Door2]);
        await watch.TickAsync(Ct);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await watch.TickAsync(Ct);
        (registry.Revision, registry.Disabled) = (6, []);
        await watch.TickAsync(Ct);

        h.Store.GapWrites.Count.ShouldBe(2);
        h.Store.GapWrites[0].Gaps.ShouldBe([new HistoryGap(_door, HistoryGaps.Disabled, start, null)]);
        h.Store.GapWrites[1].Ends.ShouldBe(
            [new HistoryGapEnd(_door, HistoryGaps.Disabled, start.AddMinutes(1)), new HistoryGapEnd(other, HistoryGaps.Disabled, start.AddMinutes(1))], ignoreOrder: true);
    }

    [Fact(DisplayName = "HIS_U_095: a device on another server or connection, or created again with its id, is noticed; a new device and a changed name are not")]
    public async Task HIS_U_095_moved()
    {
        using var h = new HistoryHarness();
        var registry = new SeriesRegistry();
        var watch = Watch(h, registry);
        await watch.TickAsync(Ct);
        h.Store.HomeWrites.Select(w => (w.Home.DeviceId, w.Home.Home is not null, w.Home.Moved)).ShouldBe([(_door, true, false), (HistoryHarness.Door2.Value, true, false)]);

        async Task<List<(Guid, bool Exists, bool Moved)>> ChangeAsync(Action change)
        {
            h.Store.HomeWrites.Clear();
            change();
            registry.Revision++;
            await watch.TickAsync(Ct);
            return [.. h.Store.HomeWrites.Select(w => (w.Home.DeviceId, w.Home.Home is not null, w.Home.Moved))];
        }

        (await ChangeAsync(() => { })).ShouldBeEmpty();
        (await ChangeAsync(() => registry.Connection = ConnectionId.New())).ShouldBe([(_door, true, true), (HistoryHarness.Door2.Value, true, true)]);
        (await ChangeAsync(() => registry.Server = SeriesRegistry.Above)).Count.ShouldBe(2);
        (await ChangeAsync(() => registry.Deleted = [HistoryHarness.Door])).ShouldBe([(_door, false, false)]);
        (await ChangeAsync(() => { })).ShouldBeEmpty();

        // Another node goes on: it knows from the database that the door was gone.
        watch = Watch(h, registry);
        (await ChangeAsync(() => registry.Deleted = [])).ShouldBe([(_door, true, true)]);
    }

    [Fact(DisplayName = "HIS_U_096: hundreds of changes of the registry are compared once, with the time of the first, and say nothing about the recording; the next ones are compared again")]
    public async Task HIS_U_096_burst()
    {
        using var h = new HistoryHarness();
        var registry = new SeriesRegistry();
        var watch = Watch(h, registry);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = watch.RunAsync(stop.Token);
        await Eventually.UntilAsync(() => registry.Compared == 1, ct: Ct);
        h.Store.HomeWrites.Clear();

        var first = h.Time.GetUtcNow();
        registry.Disabled = [HistoryHarness.Door];
        for (var i = 0; i < 300; i++)
        {
            registry.Change();
            h.Time.Advance(TimeSpan.FromMilliseconds(5));
        }

        registry.Compared.ShouldBe(1);
        await UntilAsync(h, () => h.Store.GapWrites.Count == 1);
        h.Store.GapWrites[0].Gaps.ShouldBe([new HistoryGap(_door, HistoryGaps.Disabled, first, null)]);
        registry.Compared.ShouldBe(2);
        h.Store.Recorded.ShouldBeEmpty();

        // Nothing is left over from them: the clock goes on without another comparison, until the next change.
        h.Time.Advance(TimeSpan.FromSeconds(9));
        registry.Compared.ShouldBe(2);
        var second = h.Time.GetUtcNow();
        registry.Disabled = [];
        registry.Change();
        await UntilAsync(h, () => h.Store.GapWrites.Count == 2);
        h.Store.GapWrites[1].Ends.ShouldBe([new HistoryGapEnd(_door, HistoryGaps.Disabled, second)]);

        await stop.CancelAsync();
        await run;
        registry.Change();
        h.Time.Advance(TimeSpan.FromMinutes(5));
        registry.Compared.ShouldBe(3);
    }

    /// <summary>Lets the time go on in small steps, as the loop waits for one thing after the other.</summary>
    private static Task UntilAsync(HistoryHarness h, Func<bool> condition) => Eventually.UntilAsync(
        () =>
        {
            if (condition())
            {
                return true;
            }

            h.Time.Advance(TimeSpan.FromMilliseconds(100));
            return false;
        },
        ct: Ct);

    [Fact(DisplayName = "HIS_U_091: history says up to when it has recorded: now, or while a batch waits for the database the time of its first record")]
    public async Task HIS_U_091_recorded_until()
    {
        using var h = new HistoryHarness();
        var since = h.Time.GetUtcNow();
        h.Time.Advance(TimeSpan.FromMicroseconds(700));
        var watch = Watch(h);
        LogRecord[] Batch(params DateTimeOffset[] times) => [.. times.Select((t, i) => h.Record(i + 1, RecordKinds.Health, new HealthRecordBody(Connectivity.Online, [], null), ts: t))];

        // What the log holds from before the start may still come: it says until when a node ran.
        await watch.TickAsync(Ct);
        h.Store.Recorded.ShouldBeEmpty();
        watch.Begun(Batch(since.AddMinutes(-9)));
        await watch.TickAsync(Ct);
        watch.Written(Batch(since.AddMinutes(-9), since.AddMinutes(-3), since.AddMinutes(-4)), full: true);
        await watch.TickAsync(Ct);
        h.Store.Resumed.ShouldBeEmpty();
        // The log has whole milliseconds: a record of the first one is not from before.
        watch.Written(Batch(since.AddMinutes(-2), since), full: false);
        await watch.TickAsync(Ct);
        h.Store.Resumed.ShouldBe([(since, since.AddMinutes(-2))]);
        h.Store.Recorded.ShouldBe([(h.Time.GetUtcNow(), h.Time.GetUtcNow())]);

        // A batch from a minute ago that the database does not take.
        var waiting = h.Time.GetUtcNow();
        h.Time.Advance(TimeSpan.FromMinutes(1));
        watch.Begun(Batch(waiting));
        await watch.TickAsync(Ct);
        h.Store.Recorded[^1].ShouldBe((waiting, h.Time.GetUtcNow()));

        // It was full: there is more behind it, up to its last record is what is known. Until no more has come for a while.
        var last = waiting.AddSeconds(30);
        watch.Written(Batch(waiting, last), full: true);
        await watch.TickAsync(Ct);
        h.Store.Recorded[^1].Until.ShouldBe(last);
        h.Time.Advance(TimeSpan.FromSeconds(10));
        await watch.TickAsync(Ct);
        h.Store.Recorded[^1].Until.ShouldBe(h.Time.GetUtcNow());

        // The database is down: the next tick tries again. The start is said once.
        h.Store.FailNext(1);
        await watch.TickAsync(Ct);
        h.Store.Resumed.Count.ShouldBe(1);

        // A quiet log has nothing to wait for.
        watch.Begin();
        await watch.TickAsync(Ct);
        h.Store.Resumed.Count.ShouldBe(1);
        h.Time.Advance(TimeSpan.FromSeconds(10));
        await watch.TickAsync(Ct);
        h.Store.Resumed.Count.ShouldBe(2);
    }

    private static RecordingWatch Watch(HistoryHarness h, SeriesRegistry? registry = null) =>
        new(h.Store, new GapRecorder(h.Store, h.Time), h.Settings, h.Time, h.Logger<RecordingWatch>(), registry);

    private static LogRecord Health(HistoryHarness h, long sequence, Connectivity connectivity, int minutes) =>
        h.Record(sequence, RecordKinds.Health, new HealthRecordBody(connectivity, [], null), HistoryHarness.Door, ts: At(minutes));
}
