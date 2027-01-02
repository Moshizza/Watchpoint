using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Logging;

namespace Watchpoint.Integrations.Tests;

/// <summary>What an earlier instance recorded is not recorded again (INT S7, IRT §8.5).</summary>
public sealed class RecordedEventsTests
{
    private static readonly DateTimeOffset _start = new(2026, 5, 4, 12, 0, 0, TimeSpan.Zero);
    private readonly ConnectionId _connection = ConnectionId.New();
    private readonly FakeTimeProvider _clock = new(_start);
    private readonly FakeIngest _ingest = new();
    private readonly EventsOfBefore _log = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_208_Events_the_log_has_are_dropped_and_the_log_is_read_once_and_only_for_events_of_before()
    {
        Observation one = Keyed("1", -60), two = Keyed("2", -50), three = Keyed("3", -40);
        _log.Add(one, two);
        var sut = new RecordedEvents(_connection, _ingest, _log, _clock, NullLogger.Instance);

        // Normal running: what happens now, values, and events without a key.
        var live = Keyed("9", 15);
        var plain = Keyed("8", -60) with { Id = Guid.CreateVersion7() };
        var value = plain with { Id = one.Id, Kind = ObservationKind.Property };
        (await sut.IngestAsync([live, plain, value], Ct)).Accepted.ShouldBe(3);
        _log.Reads.ShouldBeEmpty();

        var result = await sut.IngestAsync([one, plain, two, three], Ct);
        (result.Accepted, result.Unchanged).ShouldBe((2, 2));
        _ingest.Batches[^1].ShouldBe([plain, three], "in the order of the reports");
        _log.Reads.ShouldBe([_start.AddMinutes(-60) - RecordedEvents.ClockTolerance]);

        // Nothing is left of a batch; what comes later is in the part already read.
        var calls = _ingest.Calls;
        (await sut.IngestAsync([two], Ct)).ShouldBe(new IngestResult(0, 1, 0, []), new Same());
        _ingest.Calls.ShouldBe(calls);
        _log.Reads.Count.ShouldBe(1);

        // An older one: the part before is needed too.
        var older = Keyed("0", -600);
        _log.Add(older);
        (await sut.IngestAsync([older, one], Ct)).Unchanged.ShouldBe(2);
        _log.Reads.Count.ShouldBe(2);
    }

    [Fact]
    public async Task IRT_U_209_A_log_that_cannot_be_read_records_nothing_and_is_read_again()
    {
        var one = Keyed("1", -60);
        _log.Add(one);
        _log.Fails = true;
        var sut = new RecordedEvents(_connection, _ingest, _log, _clock, NullLogger.Instance);
        await Should.ThrowAsync<InvalidOperationException>(async () => await sut.IngestAsync([one], Ct));
        _ingest.Calls.ShouldBe(0, "the sink tries the batch again");

        _log.Fails = false;
        (await sut.IngestAsync([one], Ct)).Unchanged.ShouldBe(1);
        _ingest.Calls.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IRT_U_210_Past_the_limit_events_are_recorded_without_the_check_and_the_log_is_not_read_again(bool time)
    {
        Observation one = Keyed("1", -60), two = Keyed("2", -50), three = Keyed("3", -40);
        _log.Add(one, two, three);
        _log.HangsAfter = time ? 2 : null;
        using var logs = new LogCollector();
        var sut = new RecordedEvents(_connection, _ingest, _log, _clock, logs.CreateLogger("test"), maxEvents: time ? 100 : 2);

        var result = sut.IngestAsync([one, two, three], Ct).AsTask();
        if (time)
        {
            await _log.Hangs.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            _clock.Advance(RecordedEvents.MaxTime);
        }

        (await result.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Unchanged.ShouldBe(2);
        _ingest.All.ShouldBe([three]);
        (await sut.IngestAsync([Keyed("0", -600)], Ct)).Accepted.ShouldBe(1);
        _log.Reads.Count.ShouldBe(1);
        logs.WithEventId(1915).Count().ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_211_Only_the_events_of_the_connection_are_remembered()
    {
        Observation one = Keyed("1", -60), two = Keyed("2", -50);
        _log.Add(Enumerable.Range(0, 50).Select(i => Keyed("o" + i, -60) with { Connection = ConnectionId.New() }).ToArray());
        _log.Add(one, two);
        var sut = new RecordedEvents(_connection, _ingest, _log, _clock, NullLogger.Instance, maxEvents: 2);

        (await sut.IngestAsync([one, two], Ct)).Unchanged.ShouldBe(2, "the others do not count for the limit");
    }

    private Observation Keyed(string key, int minutes)
    {
        var at = _start.AddMinutes(minutes);
        return new Observation
        {
            Id = EventIds.Of(_connection, new("root", "d1"), "doorPosition.forced", key, at, null),
            Kind = ObservationKind.Event,
            SourceTime = at,
            Connection = _connection,
        };
    }

    private sealed class Same : IEqualityComparer<IngestResult>
    {
        public bool Equals(IngestResult? x, IngestResult? y) => (x?.Accepted, x?.Unchanged, x?.Rejected.Count) == (y?.Accepted, y?.Unchanged, y?.Rejected.Count);

        public int GetHashCode(IngestResult obj) => 0;
    }

    private sealed class EventsOfBefore : IEventLogReader
    {
        private readonly List<LogRecord> _records = [];

        public List<DateTimeOffset> Reads { get; } = [];

        public bool Fails { get; set; }

        /// <summary>Gets or sets after how many records the log says nothing more.</summary>
        public int? HangsAfter { get; set; }

        public TaskCompletionSource Hangs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Add(params Observation[] events) => _records.AddRange([.. events.Select((e, i) => new LogRecord(_records.Count + i + 1, new LogEnvelope(
            e.Id, RecordKinds.Event, e.SourceTime!.Value, e.SourceTime, 0, null, null, new RecordOrigin(RecordOriginType.Connection, e.Connection.Value), RecordCorrelation.None, JsonDocument.Parse("{}").RootElement)))]);

        public ValueTask<long> GetLastSequenceAsync(CancellationToken ct) => Fails ? throw new InvalidOperationException("no log") : ValueTask.FromResult((long)_records.Count);

        public ValueTask<long?> FindSequenceAsync(LogStream stream, int? partition, DateTimeOffset from, long toSequence, CancellationToken ct)
        {
            Reads.Add(from);
            return ValueTask.FromResult<long?>(1);
        }

        public async IAsyncEnumerable<LogRecord> ReadKindsAsync(LogStream stream, IReadOnlyList<string> kinds, long fromSequence, long toSequence, [EnumeratorCancellation] CancellationToken ct)
        {
            kinds.ShouldBe([RecordKinds.Event]);
            await Task.Yield();
            foreach (var record in _records)
            {
                if (record.Sequence > HangsAfter)
                {
                    Hangs.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
                }

                yield return record;
            }
        }

        public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
