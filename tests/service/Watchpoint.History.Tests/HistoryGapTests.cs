using Shouldly;
using Watchpoint.History.Internal.Gaps;
using Watchpoint.History.Tests.Fakes;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;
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

        var (ends, gaps) = h.Store.GapWrites.ShouldHaveSingleItem();
        ends.ShouldBeEmpty();
        gaps.ShouldBe(
        [
            new HistoryGap(_door, HistoryGaps.Unreachable, At(1), At(3), 3),
            new HistoryGap(_door, Kept, At(4), At(5), 6),
            new HistoryGap(HistoryHarness.Server.Value, HistoryGaps.Unreachable, At(6), null, 8),
            new HistoryGap(_door, "analog.off", At(7), null, 9),
        ], ignoreOrder: true);

        // What lasts is ended by a later batch; nothing is written for what is known already.
        await writer.WriteAsync([Health(h, 11, Connectivity.Online, 9), h.Property(12, "analog.off", WpValue.Decimal(3), ts: At(9)), h.Property(13, Kept, WpValue.Decimal(7), ts: At(9))], Ct);
        h.Store.GapWrites.Count.ShouldBe(1);
        await writer.WriteAsync([h.Record(14, RecordKinds.Health, new HealthRecordBody(Connectivity.Online, [], null), server: HistoryHarness.Server, ts: At(10))], Ct);
        h.Store.GapWrites[1].Ends.ShouldBe([new HistoryGapEnd(HistoryHarness.Server.Value, HistoryGaps.Unreachable, At(10), 14)]);
        h.Store.GapWrites[1].Gaps.ShouldBeEmpty();
    }

    [Fact(DisplayName = "HIS_U_089: a batch that could not be written is judged the same again; who begins to record takes the gaps that last from the database")]
    public async Task HIS_U_089_repeated_and_restarted()
    {
        using var h = new HistoryHarness(null, (Kept, new HistoryPolicy("onChange")));
        h.Store.OpenGaps.Add((_door, HistoryGaps.Unreachable));
        var writer = h.PropertyWriter();
        LogRecord[] batch = [Health(h, 1, Connectivity.Online, 0), h.Property(2, Kept, WpValue.Decimal(5), Quality.Bad, ts: At(1))];

        h.Store.FailNext(1);
        await Should.ThrowAsync<InvalidOperationException>(() => writer.WriteAsync(batch, Ct));
        await writer.WriteAsync(batch, Ct);

        var (ends, gaps) = h.Store.GapWrites.ShouldHaveSingleItem();
        ends.ShouldBe([new HistoryGapEnd(_door, HistoryGaps.Unreachable, At(0), 1)]);
        gaps.ShouldBe([new HistoryGap(_door, Kept, At(1), null, 2)]);
    }

    [Fact(DisplayName = "HIS_U_090: a disabled device is a gap until it is enabled again; its reports are dropped, so nothing else says so")]
    public async Task HIS_U_090_disabled()
    {
        using var h = new HistoryHarness();
        var recorder = new GapRecorder(h.Store);

        var other = HistoryHarness.Door2.Value;
        h.Store.OpenGaps.Add((other, HistoryGaps.Disabled));
        var registry = new SeriesRegistry { Revision = 0 };
        var watch = new RecordingWatch(h.Store, recorder, h.Settings, h.Time, h.Logger<RecordingWatch>(), registry);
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
        h.Store.GapWrites[0].Gaps.ShouldBe([new HistoryGap(_door, HistoryGaps.Disabled, start, null, 0)]);
        h.Store.GapWrites[1].Ends.ShouldBe(
            [new HistoryGapEnd(_door, HistoryGaps.Disabled, start.AddMinutes(1), 0), new HistoryGapEnd(other, HistoryGaps.Disabled, start.AddMinutes(1), 0)], ignoreOrder: true);
    }

    [Fact(DisplayName = "HIS_U_091: history says up to when it has recorded: now, or while a batch waits for the database the time of its first record")]
    public async Task HIS_U_091_recorded_until()
    {
        using var h = new HistoryHarness();
        var watch = new RecordingWatch(h.Store, new GapRecorder(h.Store), h.Settings, h.Time, h.Logger<RecordingWatch>());
        var since = h.Time.GetUtcNow();

        h.Time.Advance(TimeSpan.FromMinutes(1));
        await watch.TickAsync(Ct);
        h.Store.Recorded[^1].ShouldBe((h.Time.GetUtcNow(), since));

        // A batch from a minute ago that the database does not take.
        var waiting = h.Time.GetUtcNow();
        h.Time.Advance(TimeSpan.FromMinutes(1));
        watch.Begun(waiting);
        await watch.TickAsync(Ct);
        h.Store.Recorded[^1].Until.ShouldBe(waiting);

        // It was full: there is more behind it, up to its last record is what is known.
        var last = waiting.AddSeconds(30);
        watch.Written(last, full: true);
        await watch.TickAsync(Ct);
        h.Store.Recorded[^1].Until.ShouldBe(last);

        watch.Written(last, full: false);
        await watch.TickAsync(Ct);
        h.Store.Recorded[^1].Until.ShouldBe(h.Time.GetUtcNow());

        // The database is down: the next tick tries again.
        h.Store.FailNext(1);
        await watch.TickAsync(Ct);
    }

    private static LogRecord Health(HistoryHarness h, long sequence, Connectivity connectivity, int minutes) =>
        h.Record(sequence, RecordKinds.Health, new HealthRecordBody(connectivity, [], null), HistoryHarness.Door, ts: At(minutes));
}
