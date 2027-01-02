using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>The client keys a node learns from the log (spec CMD §8.2): A ran everything until now, B starts later and has what a snapshot gives it.</summary>
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class ClientKeyReaderTests : IAsyncDisposable
{
    private readonly CommandsHarness _a = new();
    private readonly CommandsHarness _b = new(keysRead: false);
    private readonly KeyLog _log;
    private readonly GroupClientKeys _groupKeys;
    private readonly ClientKeyReader _reader;

    public ClientKeyReaderTests()
    {
        _log = new KeyLog(() => _a.Log);
        _groupKeys = new GroupClientKeys(_a.Sys, CommandsHarness.Records, _b.Options, _b.Time);
        _reader = new ClientKeyReader(_b.Directory, _groupKeys, _log, _log, CommandsHarness.Records, _b.Options, _b.Time, _b.LoggerOf<ClientKeyReader>());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Requested(CommandsHarness node) => node.Log.Count(r => r.Envelope.Kind == CommandRecordKinds.Requested);

    public async ValueTask DisposeAsync()
    {
        await _reader.StopAsync(CancellationToken.None);
        _reader.Dispose();
        _groupKeys.Dispose();
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Fact]
    public async Task CMD_U_150_A_node_that_starts_knows_the_keys_of_the_window_from_the_log()
    {
        var tooOld = await _a.AcceptAsync(_a.Request(key: "too old"));
        Advance(TimeSpan.FromHours(2));
        var first = await _a.AcceptAsync(_a.Request(key: "once"));
        await _a.AcceptAsync(_a.Request());
        (await _a.Service.CancelAsync(first.Id, _a.User(), Ct)).ShouldBeSuccess();
        Advance(TimeSpan.FromHours(23));

        await _reader.StartAsync(Ct);

        (await _b.AcceptAsync(_b.Request(key: "once"))).Id.ShouldBe(first.Id);
        (await _b.Service.RequestAsync(_b.Request(key: "once", reason: "another"), Ct)).Error.Code.Value.ShouldBe("commands.key_reused");
        Requested(_b).ShouldBe(0);
        (await _b.AcceptAsync(_b.Request(key: "too old"))).Id.ShouldNotBe(tooOld.Id);

        // The same key of somebody else is another one.
        (await _b.AcceptAsync(_b.Request(key: "once", issuer: _b.User(_b.Supervisor)))).Id.ShouldNotBe(first.Id);
        await ReaderEndsAsync();
        _b.Logs.Entries.Single(e => e.EventId == 2449).RenderedMessage.ShouldContain("of 1 commands");
    }

    [Fact]
    public async Task CMD_U_151_Until_the_keys_are_read_an_unknown_key_waits_and_is_then_refused_and_nothing_else_waits()
    {
        var first = await _a.AcceptAsync(_a.Request(key: "once"));
        _b.Follow(_a.Log); // open there: known without reading
        (await _b.AcceptAsync(_b.Request(key: "once"))).Id.ShouldBe(first.Id);
        var free = await _b.AcceptAsync(_b.Request());
        (await _b.Service.CancelAsync(free.Id, _b.User(), Ct)).ShouldBeSuccess();
        var before = _b.Log.Count;

        var asked = _b.Service.RequestAsync(_b.Request(key: "new"), Ct);
        var group = _b.Service.RequestAsync(_b.Request(key: "group", reason: "drill") with { Target = new CommandTargetSpec.Devices([_b.Door]) }, Ct);
        _b.Time.Advance(CommandService.KeysWithin - TimeSpan.FromMilliseconds(1));
        asked.IsCompleted.ShouldBeFalse();
        await Eventually.UntilAsync(
            () =>
            {
                _b.Time.Advance(TimeSpan.FromSeconds(1));
                return asked.IsCompleted && group.IsCompleted;
            },
            ct: Ct);
        (await asked).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotYetCode);
        (await group).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotYetCode);
        _b.Log.Count.ShouldBe(before);
        _b.Sys.Records.ShouldBeEmpty();

        // The reading ends while the request waits.
        var waits = _b.Service.RequestAsync(_b.Request(key: "new"), Ct);
        waits.IsCompleted.ShouldBeFalse();
        await _reader.StartAsync(Ct);
        (await waits).ShouldBeSuccess();
    }

    [Fact]
    public async Task CMD_U_152_The_owner_does_not_take_a_request_before_it_has_read_the_keys_whoever_asks()
    {
        await _a.AcceptAsync(_a.Request(key: "once"));
        await using var asking = new CommandsHarness();
        asking.Operations.Owner = _ => _b;

        (await asking.Service.RequestAsync(asking.Request(key: "once"), Ct)).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotYetCode);
        _b.Partitions.Appended += asking.Follow;
        asking.Partitions.Owns = _ => false;
        (await asking.Service.RequestAsync(asking.Request(), Ct)).ShouldBeSuccess();
        Requested(_b).ShouldBe(1);

        await _reader.StartAsync(Ct);
        await _b.Directory.Keys.Complete.WaitAsync(Ct);
        (await asking.AcceptAsync(asking.Request(key: "once"))).Id.ShouldBe(_a.Log[0].Envelope.Corr.Command!.Value);
        Requested(_b).ShouldBe(1);
    }

    [Fact]
    public async Task CMD_U_153_A_command_between_the_end_of_the_reading_and_the_first_record_applied_is_read_too()
    {
        await _a.AcceptAsync(_a.Request(key: "before"));
        CommandAccepted? between = null;
        _log.EndTaken = async () =>
        {
            // The end is known. Now A does one more, and B gets the partition with a snapshot that is after it.
            _log.EndTaken = null;
            between = await _a.AcceptAsync(_a.Request(key: "between"));
            Restore(_a.Log[^1].Sequence);
        };

        await _reader.StartAsync(Ct);

        (await _b.AcceptAsync(_b.Request(key: "between"))).Id.ShouldBe(between!.Id);
        Requested(_b).ShouldBe(0);
        _log.Readings.ShouldBe(2);

        // What this node applied itself is not read again, and a snapshot that is not further skips nothing.
        await _a.AcceptAsync(_a.Request(key: "followed"));
        _b.Follow(_a.Log.TakeLast(2));
        Restore(_a.Log[^1].Sequence);
        _b.Directory.Keys.IsComplete.ShouldBeTrue();

        // One that is further makes the keys unknown again, until they are read.
        var skipped = await _a.AcceptAsync(_a.Request(key: "skipped"));
        _log.Unavailable = true;
        Restore(_a.Log[^1].Sequence);
        _b.Directory.Keys.IsComplete.ShouldBeFalse();
        _log.Unavailable = false;
        await PumpAsync(() => _b.Directory.Keys.IsComplete);
        (await _b.AcceptAsync(_b.Request(key: "skipped"))).Id.ShouldBe(skipped.Id);
    }

    [Fact]
    public async Task CMD_U_154_A_log_that_does_not_answer_is_asked_again_and_told_after_a_minute()
    {
        var first = await _a.AcceptAsync(_a.Request(key: "once"));
        _log.Unavailable = true;
        await _reader.StartAsync(Ct);
        await PumpAsync(() => _b.Logs.Entries.Any(e => e.EventId == 2450));
        _b.Directory.Keys.IsComplete.ShouldBeFalse();
        Requested(_b).ShouldBe(0);

        _log.Unavailable = false;
        await PumpAsync(() => _b.Directory.Keys.IsComplete);
        (await _b.AcceptAsync(_b.Request(key: "once"))).Id.ShouldBe(first.Id);
    }

    [Fact]
    public async Task CMD_U_155_A_log_that_is_replaced_during_the_reading_is_read_again()
    {
        await _a.AcceptAsync(_a.Request(key: "once"));
        _log.EndTaken = () =>
        {
            _log.EndTaken = null;
            new PendingCommandSnapshot(_b.Processor, _b.Time).GoOn(Partitioning.Of(_b.Door), new SnapshotPosition(0), reset: true);
            return Task.CompletedTask;
        };

        await _reader.StartAsync(Ct);
        await PumpAsync(() => _b.Directory.Keys.IsComplete);

        _log.Readings.ShouldBe(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(10)]
    public async Task CMD_U_157_The_parts_of_the_log_have_no_hole_and_no_overlap(int commands)
    {
        // A command at every sequence, so also on both sides of every seam.
        for (var i = 0; i < commands; i++)
        {
            await _a.AcceptAsync(_a.Request(key: $"key {i}"));
        }

        _log.Only = CommandRecordKinds.Requested;
        await _reader.StartAsync(Ct);
        await _b.Directory.Keys.Complete.WaitAsync(Ct);
        await ReaderEndsAsync();

        _b.Logs.Entries.Single(e => e.EventId == 2449).RenderedMessage.ShouldContain($"of {commands} commands");
        _log.Follows.Count.ShouldBe(Math.Min(commands, ClientKeyReader.MaxParts));
        for (var i = 0; i < commands; i++)
        {
            _b.Directory.FindKey(_a.Operator, $"key {i}", _b.Time.GetUtcNow()).ShouldNotBeNull();
        }
    }

    [Fact]
    public async Task CMD_U_158_A_part_that_fails_is_read_again_alone_and_the_keys_wait_for_it()
    {
        for (var i = 0; i < 8; i++)
        {
            await _a.AcceptAsync(_a.Request(key: $"key {i}"));
        }

        _log.Only = CommandRecordKinds.Requested;
        _log.Fails = 5; // the third of the parts 1, 3, 5, 7
        await _reader.StartAsync(Ct);
        await PumpAsync(() => _log.Follows.Count(from => from == 5) > 2 && _b.Directory.FindKey(_a.Operator, "key 7", _b.Time.GetUtcNow()) is not null);
        _b.Directory.Keys.IsComplete.ShouldBeFalse();
        _b.Directory.FindKey(_a.Operator, "key 4", _b.Time.GetUtcNow()).ShouldBeNull();

        _log.Fails = null;
        await PumpAsync(() => _b.Directory.Keys.IsComplete);
        _b.Directory.FindKey(_a.Operator, "key 4", _b.Time.GetUtcNow()).ShouldNotBeNull();
        _log.Readings.ShouldBe(1);
        _log.Follows.Where(from => from != 5).Order().ShouldBe([1, 3, 7]);
        await ReaderEndsAsync();
        _b.Logs.Entries.Single(e => e.EventId == 2449).RenderedMessage.ShouldContain("of 8 commands");
    }

    private void Restore(long position)
    {
        var commands = new PendingCommandSnapshot(_b.Processor, _b.Time);
        commands.Restore(Partitioning.Of(_b.Door), []);
        ((ISnapshotParticipant)commands).RestoreCheckpoint(Partitioning.Of(_b.Door), position);
    }

    private void Advance(TimeSpan by)
    {
        _a.Time.Advance(by);
        _b.Time.Advance(by);
    }

    /// <summary>The reader says how many keys it read after they are known to everybody: when it has ended, the line is there.</summary>
    private Task ReaderEndsAsync() => _reader.StopAsync(Ct);

    private Task PumpAsync(Func<bool> until) => Eventually.UntilAsync(
        () =>
        {
            _b.Time.Advance(TimeSpan.FromSeconds(1));
            return until();
        },
        ct: Ct);

    /// <summary>The log of A.</summary>
    private sealed class KeyLog(Func<IReadOnlyList<LogRecord>> all) : ILogConsumerFactory, IEventLogReader
    {
        /// <summary>Only the records of this kind are there, numbered from 1 without a gap.</summary>
        public string? Only { get; set; }

        /// <summary>A reading that begins here fails.</summary>
        public long? Fails { get; set; }

        /// <summary>Where the readings began.</summary>
        public ConcurrentQueue<long> Follows { get; } = new();

        public bool Unavailable { get; set; }

        /// <summary>Called when a reading knows its end.</summary>
        public Func<Task>? EndTaken { get; set; }

        public int Readings { get; private set; }

        public async ValueTask<long> GetRecoverySequenceAsync(LogStream stream, CancellationToken ct)
        {
            if (Unavailable)
            {
                throw new PipelineException(PipelineErrors.LogUnavailable("test"));
            }

            Readings++;
            var end = Records().Select(r => r.Sequence).DefaultIfEmpty(0).Max();
            if (EndTaken is { } taken)
            {
                await taken();
            }

            return end;
        }

        public ValueTask<long?> FindSequenceAsync(LogStream stream, int? partition, DateTimeOffset from, long toSequence, CancellationToken ct) =>
            ValueTask.FromResult(Records().FirstOrDefault(r => r.Envelope.Ts >= from && r.Sequence <= toSequence)?.Sequence);

        public async IAsyncEnumerable<LogFollowerBatch> FollowAsync(
            LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Follows.Enqueue(fromSequence!.Value);
            yield return new LogFollowerBatch([], fromSequence.Value - 1);
            if (Fails == fromSequence)
            {
                throw new PipelineException(PipelineErrors.LogUnavailable("test"));
            }

            var there = Records();
            yield return new LogFollowerBatch([.. there.Where(r => r.Sequence >= fromSequence && kindFilter.Contains(r.Envelope.Kind))], there[^1].Sequence);
        }

        private IReadOnlyList<LogRecord> Records() =>
            Only is { } kind ? [.. all().Where(r => r.Envelope.Kind == kind).Select((r, i) => r with { Sequence = i + 1 })] : all();

        public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options) => throw new NotSupportedException();

        public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<long> GetLastSequenceAsync(CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
