using Shouldly;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Log;
using Watchpoint.Pipeline.Internal.Nats;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>A log that was lost or restored under a running node (spec PIP §5.6).</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class ReplacedLogTests : IAsyncDisposable
{
    private static readonly LogConsumerOptions _options = new(MaxBatch: 100);

    private readonly PipelineHarness _harness = new();
    private readonly InMemoryEventLogIdentityStore _store = new();
    private readonly Reports _reports = new();
    private readonly List<EventLogWatcher> _watchers = [];
    private int _n;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Stream => _harness.LogStreamName;

    public async ValueTask DisposeAsync()
    {
        foreach (var watcher in _watchers)
        {
            await watcher.DisposeAsync();
        }

        _harness.Dispose();
    }

    [Fact]
    public async Task PIP_U_095_Running_consumer_reads_every_record_of_a_restored_log()
    {
        var watcher = Watcher();
        await using var consumer = Consumers(watcher).CreateDurable("history", LogStream.Log, [], _options);
        await using var batches = consumer.ReadBatchesAsync(Ct).GetAsyncEnumerator(Ct);
        await AppendAsync(5);
        await watcher.CheckAllAsync(Ct);
        (await NextAsync(batches)).ShouldBe([1L, 2L, 3L, 4L, 5L]);
        var backup = _harness.Broker.Take(Stream);
        await AppendAsync(5);
        await watcher.CheckAllAsync(Ct);
        (await NextAsync(batches)).ShouldBe([6L, 7L, 8L, 9L, 10L]);

        // The server's files are put back: same creation time, and new records take the numbers 6 and up again.
        _harness.Broker.Restore(backup);
        var fresh = await AppendAsync(3);

        var read = new List<LogRecord>();
        while (read.Count(r => fresh.Contains(r.Envelope.Id)) < 3)
        {
            (await batches.MoveNextAsync()).ShouldBeTrue();
            read.AddRange(batches.Current.Records);
            await batches.Current.AckAsync(Ct);
        }

        read.Select(r => r.Sequence).ShouldBe([1L, 2L, 3L, 4L, 5L, 6L, 7L, 8L]); // again from the start: history writes by record id
        watcher.Generation(LogStream.Log).ShouldBe(1);
        _reports.All.ShouldHaveSingleItem().Stream.ShouldBe(Stream);
    }

    [Fact]
    public async Task PIP_U_133_A_former_leader_that_has_less_is_no_other_log_and_no_end_of_a_replay()
    {
        var watcher = Watcher();
        await AppendAsync(10);
        await watcher.CheckAllAsync(Ct);
        _harness.Broker.FormerLeaderEnd = 5;

        await watcher.CheckAllAsync(Ct);

        watcher.Generation(LogStream.Log).ShouldBe(0);
        _reports.All.ShouldBeEmpty();
        (await _harness.Reader.GetLastSequenceAsync(Ct)).ShouldBe(10);
        (await _harness.Reader.ReadPartitionsAsync(Enumerable.Range(0, 64).ToHashSet(), 1, Ct).CountAsync(Ct)).ShouldBe(10);
    }

    [Fact]
    public async Task PIP_U_096_A_restore_the_stream_has_already_passed_is_noticed_by_the_record_at_the_position()
    {
        var watcher = Watcher();
        await AppendAsync(5);
        var backup = _harness.Broker.Take(Stream);
        await AppendAsync(5);
        await watcher.CheckAllAsync(Ct);

        _harness.Broker.Restore(backup);
        await AppendAsync(20); // nothing is smaller than before
        await watcher.CheckAllAsync(Ct);

        watcher.Generation(LogStream.Log).ShouldBe(1);
        var replacement = watcher.Unacknowledged.ShouldHaveSingleItem();
        replacement.NewestHad.ShouldNotBeNull();
        replacement.NewestNow.ShouldNotBeNull();

        // A node that was off meanwhile, or another one, reads it from the store and reports nothing again.
        var other = Watcher();
        await other.CheckAllAsync(Ct);
        other.Generation(LogStream.Log).ShouldBe(1);
        _reports.All.Count.ShouldBe(1);

        // It stays until somebody acknowledges it.
        await watcher.CheckAllAsync(Ct);
        watcher.Unacknowledged.Count.ShouldBe(1);
        (await watcher.AcknowledgeAsync(Stream, 2, "operator", Ct)).ShouldBeFalse();
        (await watcher.AcknowledgeAsync(Stream, 1, "operator", Ct)).ShouldBeTrue();
        await other.CheckAllAsync(Ct);
        watcher.Unacknowledged.ShouldBeEmpty();
        other.Unacknowledged.ShouldBeEmpty();
    }

    [Fact]
    public async Task PIP_U_097_No_answer_retention_and_a_hole_are_not_a_replaced_log()
    {
        var watcher = Watcher();
        await AppendAsync(10);
        await watcher.CheckAllAsync(Ct);

        _harness.Broker.StateUnavailable = true;
        await watcher.CheckAllAsync(Ct);
        _harness.Broker.StateUnavailable = false;
        await watcher.CheckAllAsync(Ct);

        _harness.Broker.Purge(Stream, 10); // retention took the record that was seen last
        await watcher.CheckAllAsync(Ct);
        await AppendAsync(5);
        await watcher.CheckAllAsync(Ct);

        watcher.Generation(LogStream.Log).ShouldBe(0);
        watcher.Unacknowledged.ShouldBeEmpty();
        _reports.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task PIP_U_098_A_missing_stream_is_created_again_after_a_while_by_one_node()
    {
        var first = Watcher();
        var second = Watcher();
        await AppendAsync(5);
        await first.CheckAllAsync(Ct);
        await second.CheckAllAsync(Ct);
        _harness.Broker.ManagementCalls.Clear();

        _harness.Broker.Lose(Stream);
        await first.CheckAllAsync(Ct);
        await second.CheckAllAsync(Ct);
        _harness.Time.Advance(TimeSpan.FromSeconds(29));
        await first.CheckAllAsync(Ct);

        // A log that does not answer is not one that says the stream is missing: the time starts again.
        _harness.Broker.StateUnavailable = true;
        await first.CheckAllAsync(Ct);
        _harness.Broker.StateUnavailable = false;
        await first.CheckAllAsync(Ct);
        _harness.Time.Advance(TimeSpan.FromSeconds(29));
        await first.CheckAllAsync(Ct);
        _harness.Broker.ManagementCalls.ShouldBeEmpty();

        _harness.Time.Advance(TimeSpan.FromSeconds(1));
        await first.CheckAllAsync(Ct);
        await second.CheckAllAsync(Ct);
        _harness.Broker.ManagementCalls.Count(c => c == "create " + Stream).ShouldBe(1);

        await first.CheckAllAsync(Ct);
        await second.CheckAllAsync(Ct);
        first.Generation(LogStream.Log).ShouldBe(1);
        second.Generation(LogStream.Log).ShouldBe(1);
        _reports.All.ShouldHaveSingleItem().NewestNow.ShouldBeNull();
    }

    [Fact]
    public async Task PIP_U_101_A_follower_of_a_restored_log_shows_only_what_is_new()
    {
        var watcher = Watcher();
        await using var batches = Consumers(watcher)
            .FollowAsync(LogStream.Log, [], 1, 100, TimeSpan.FromSeconds(1), Ct).GetAsyncEnumerator(Ct);
        (await batches.MoveNextAsync()).ShouldBeTrue(); // the start position
        await AppendAsync(3);
        _harness.Time.Advance(TimeSpan.FromMinutes(1));
        await AppendAsync(2);
        await watcher.CheckAllAsync(Ct);
        (await ReadAsync(batches, 5)).Select(r => r.Sequence).ShouldBe([1L, 2L, 3L, 4L, 5L]);
        var backup = _harness.Broker.Take(Stream);
        _harness.Time.Advance(TimeSpan.FromMinutes(1));
        await AppendAsync(5);
        await watcher.CheckAllAsync(Ct);
        (await ReadAsync(batches, 5)).Count.ShouldBe(5);

        // The files are put back, and time passes before something new is written.
        _harness.Broker.Restore(backup);
        _harness.Time.Advance(TimeSpan.FromMinutes(1));
        var fresh = await AppendAsync(3);
        await watcher.CheckAllAsync(Ct);

        var read = await ReadAsync(batches, 3);
        read.Select(r => r.Envelope.Id).ShouldBe(fresh, ignoreOrder: true); // none of the five old ones: they were shown, or are old news
        read.Select(r => r.Sequence).ShouldBe([6L, 7L, 8L]);
        watcher.ResumeFrom(LogStream.Log).ShouldBe(6);
        var left = _harness.Logs.WithEventId(1680).ShouldHaveSingleItem();
        left.Properties["Count"].ShouldBe(5L);
    }

    [Fact]
    public async Task PIP_U_103_A_hole_in_the_log_does_not_move_the_resume_point_past_newer_records()
    {
        var watcher = Watcher();
        await AppendAsync(3);
        var backup = _harness.Broker.Take(Stream);
        _harness.Time.Advance(TimeSpan.FromMinutes(1));
        await AppendAsync(1);
        await watcher.CheckAllAsync(Ct);

        _harness.Broker.Restore(backup);
        _harness.Time.Advance(TimeSpan.FromMinutes(1));
        await AppendAsync(7); // 4 to 10, all new
        _harness.Broker.Remove(Stream, 6); // the first place the search looks at
        await watcher.CheckAllAsync(Ct);

        watcher.ResumeFrom(LogStream.Log).ShouldBe(4);
    }

    [Fact]
    public async Task PIP_U_117_A_consumer_says_which_generation_a_record_is_of_and_copies_count_as_the_one_before()
    {
        var watcher = Watcher();
        await using var consumer = Consumers(watcher).CreateDurable("history", LogStream.Log, [], _options);
        await using var batches = consumer.ReadBatchesAsync(Ct).GetAsyncEnumerator(Ct);
        await AppendAsync(3);
        var backup = _harness.Broker.Take(Stream);
        _harness.Time.Advance(TimeSpan.FromMinutes(1));
        await AppendAsync(1);
        await watcher.CheckAllAsync(Ct);
        (await batches.MoveNextAsync()).ShouldBeTrue();
        batches.Current.Records.Select(r => r.Generation).ShouldAllBe(g => g == 0);
        await batches.Current.AckAsync(Ct);
        _harness.Broker.Restore(backup);
        _harness.Time.Advance(TimeSpan.FromMinutes(1));
        await AppendAsync(2);
        await watcher.CheckAllAsync(Ct);

        var read = new List<LogRecord>();
        while (read.Count < 5)
        {
            (await batches.MoveNextAsync()).ShouldBeTrue();
            read.AddRange(batches.Current.Records);
            await batches.Current.AckAsync(Ct);
        }

        watcher.Generation(LogStream.Log).ShouldBe(1);
        read.Select(r => (r.Sequence, r.Generation)).ShouldBe([(1L, 0), (2L, 0), (3L, 0), (4L, 1), (5L, 1)]);
    }

    [Fact]
    public async Task PIP_U_129_A_stream_that_moved_to_another_store_is_the_same_one()
    {
        await AppendAsync(5);
        await Watcher().CheckAllAsync(Ct);
        var before = Watcher();
        await before.CheckAllAsync(Ct);
        var known = before.Stream(LogStream.Log).ShouldNotBeNull();

        // The records and numbers are the same, the creation time is not.
        var moves = new Moves();
        MoveStream(moves);
        var watcher = Watcher(moves);
        await watcher.CheckAllAsync(Ct);
        (watcher.Generation(LogStream.Log), watcher.Stream(LogStream.Log), watcher.Unacknowledged.Count).ShouldBe((0, known, 0));
        var end = (await new EventLogReader(_harness.Broker, _harness.Options, _harness.Time, _harness.Logger<EventLogReader>(), watcher).GetEndAsync(LogStream.Log, Ct))!;
        (end.Stream, end.LastSequence).ShouldBe((known, 5L));

        // It goes on, a node that joined later knows it from the database alone, and a second move changes nothing either.
        await AppendAsync(2);
        await watcher.CheckAllAsync(Ct);
        var joined = Watcher();
        await joined.CheckAllAsync(Ct);
        (joined.Generation(LogStream.Log), joined.Stream(LogStream.Log)).ShouldBe((0, known));
        MoveStream(moves);
        await watcher.CheckAllAsync(Ct);
        (watcher.Generation(LogStream.Log), watcher.Stream(LogStream.Log)).ShouldBe((0, known));
        _reports.All.ShouldBeEmpty();

        // Another creation time nobody knows of, and one that was moved but lacks a record: replaced.
        MoveStream(null);
        await watcher.CheckAllAsync(Ct);
        watcher.Generation(LogStream.Log).ShouldBe(1);
        watcher.Stream(LogStream.Log).ShouldNotBe(known);
        var backup = _harness.Broker.Take(Stream);
        await AppendAsync(1);
        await watcher.CheckAllAsync(Ct);
        _harness.Broker.Restore(backup);
        MoveStream(moves);
        await watcher.CheckAllAsync(Ct);
        watcher.Generation(LogStream.Log).ShouldBe(2);
    }

    /// <summary>The stream in another store; <paramref name="moves"/> knows it.</summary>
    private void MoveStream(Moves? moves)
    {
        var before = _harness.Broker.Take(Stream);
        var after = before with { Created = before.Created.AddDays(1) };
        _harness.Broker.Restore(after);
        moves?.All.Add((Stream, before.Created.UtcTicks, after.Created.UtcTicks));
    }

    private sealed class Moves : IEventLogMoves
    {
        public HashSet<(string, long, long)> All { get; } = [];

        public bool IsSameStream(string stream, long before, long now) => All.Contains((stream, before, now));
    }

    /// <summary>Reads until <paramref name="count"/> records came.</summary>
    private async Task<List<LogRecord>> ReadAsync(IAsyncEnumerator<LogFollowerBatch> batches, int count)
    {
        var read = new List<LogRecord>();
        while (read.Count < count)
        {
            var next = batches.MoveNextAsync().AsTask();
            for (var i = 0; i < 1000 && !next.IsCompleted; i++)
            {
                _harness.Time.Advance(TimeSpan.FromSeconds(1));
                await Task.Yield();
            }

            (await next).ShouldBeTrue();
            read.AddRange(batches.Current.Records);
        }

        return read;
    }

    private EventLogWatcher Watcher(IEventLogMoves? moves = null)
    {
        var setup = new StreamProvisioner(_harness.Broker, _harness.Options, _harness.Time, _harness.Logger<StreamProvisioner>());
        var watcher = new EventLogWatcher(_harness.Broker, _store, setup, _harness.Options, _harness.Time, _harness.Logger<EventLogWatcher>(), _reports, moves);
        _watchers.Add(watcher);
        return watcher;
    }

    private LogConsumerFactory Consumers(IEventLogIdentity identity) =>
        new(_harness.Broker, _harness.Options, _harness.Time, _harness.Loggers, identity);

    private async Task<HashSet<Guid>> AppendAsync(int count)
    {
        var records = Enumerable.Range(0, count).Select(_ => _harness.Envelope(++_n, PipelineHarness.DeviceIn(1))).ToList();
        await _harness.Writer.AppendAsync(records, Ct);
        return [.. records.Select(r => r.Id)];
    }

    private static async Task<long[]> NextAsync(IAsyncEnumerator<LogRecordBatch> batches)
    {
        (await batches.MoveNextAsync()).ShouldBeTrue();
        await batches.Current.AckAsync(Ct);
        return [.. batches.Current.Records.Select(r => r.Sequence)];
    }

    private sealed class Reports : ILogReplacedReport
    {
        public List<LogReplacement> All { get; } = [];

        public ValueTask ReportAsync(LogReplacement replacement, CancellationToken ct)
        {
            All.Add(replacement);
            return ValueTask.CompletedTask;
        }
    }
}
