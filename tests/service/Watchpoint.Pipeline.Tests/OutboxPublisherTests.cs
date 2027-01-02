using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Tests.Fakes;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>The registry outbox publisher on the in-memory broker and an in-memory outbox (spec PIP §5.5, §14; T1.09b).</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class OutboxPublisherTests : IDisposable
{
    private readonly TestClock _clock = new(TestTime.Start);
    private readonly PipelineHarness _harness;
    private readonly FakeRegistryOutbox _outbox;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _running = [];
    private readonly SignallingLogger _log;
    private FakeLeaseGate? _gate;

    public OutboxPublisherTests()
    {
        _harness = new PipelineHarness(time: _clock);
        _outbox = new FakeRegistryOutbox(_harness.Time);
        _log = new SignallingLogger(_harness.Logger<RegistryOutboxPublisher>(), _clock);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string CfgStream => _harness.Naming.StreamName(LogStream.Cfg);

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _gate?.Dispose();
        _harness.Dispose();
    }

    [Fact]
    public async Task PIP_U_051_Outbox_published_in_revision_order_with_revision_dedup_id()
    {
        // Written out of order (the fake lets us), unsent: the publisher sends them by revision, one at a time.
        var r3 = _outbox.Add(3);
        var r1 = _outbox.Add(1, user: "0192a9d0-0000-7000-8000-000000000001");
        var r2 = _outbox.Add(2);
        var publisher = Start();

        await MarkedAsync(3);
        await HappensAsync(_outbox.IdleAsync); // the round is over

        var stored = _harness.Broker.Messages(CfgStream);
        stored.Select(m => m.Headers["Nats-Msg-Id"]).ShouldBe(Enumerable.Range(1, 3).Select(r => RegistryOutboxPublisher.RecordId(r).ToString("D")));
        stored.ShouldAllBe(m => m.Headers["Wp-Kind"] == RecordKinds.RegistryChanged && m.Subject == _harness.Options.SubjectPrefix + ".cfg.registry.changed");
        _harness.Broker.PublishAttempts.Select(a => a.MessageId).ShouldBe(stored.Select(m => m.Headers["Nats-Msg-Id"]));

        // The record is the registry.changed body of PIP §5.3; a user id in the context becomes the origin.
        var records = await _harness.Reader.ReadGlobalAsync(LogStream.Cfg, 1, Ct).ToListAsync();
        records.Select(r => r.Envelope.Id).ShouldBe(new[] { r1, r2, r3 }.Select(r => RegistryOutboxPublisher.RecordId(r.Revision)));
        var body = records[0].BodyAs<RegistryChangedBody>(_harness.Registry);
        body.Revision.ShouldBe(1);
        body.Context.ShouldBe(new RegistryChangedContext(r1.Context.Actor!.Value.Value.ToString(), r1.Context.Origin, null));
        body.Changes.ShouldBe([new RegistryChangedEntity("device", r1.Changes[0].Id, "updated")]);
        records[0].Envelope.Origin.ShouldBe(new RecordOrigin(RecordOriginType.User, r1.Context.Actor!.Value.Value));
        records[0].Envelope.Ts.ShouldBe(r1.CreatedAt);
        records[1].Envelope.Origin.ShouldBe(RecordOrigin.System);

        // The id is a function of the revision (UUID v8), so a repeated publish is a duplicate for the log.
        RegistryOutboxPublisher.RecordId(7).ShouldBe(RegistryOutboxPublisher.RecordId(7));
        RegistryOutboxPublisher.RecordId(7).ShouldNotBe(RegistryOutboxPublisher.RecordId(8));
        RegistryOutboxPublisher.RecordId(7).Version.ShouldBe(8);
        RegistryOutboxPublisher.RecordId(7).Variant.ShouldBeInRange(8, 11); // RFC 4122 variant (bits 10xx)

        // A record committed later wakes the idle publisher without waiting for the poll interval.
        _outbox.Add(4);
        await MarkedAsync(1);
        _outbox.SentRevisions.ShouldBe([1L, 2L, 3L, 4L]);
        _harness.Broker.Messages(CfgStream).Count.ShouldBe(4);
        _harness.Logs.WithEventId(1612).ShouldHaveSingleItem().Properties["Records"].ShouldBe(3); // the backlog; a single record logs nothing
        await StopAsync(publisher);
    }

    [Fact]
    public async Task PIP_U_052_Outbox_retries_with_back_off_while_the_log_is_down_then_catches_up()
    {
        _outbox.Add(1);
        _outbox.Add(2);
        _harness.Broker.PublishFault = (_, _) => PublishFault.Lost;
        var publisher = Start();

        // Every attempt fails after Log:AppendTimeout; the publisher waits 1 s, 2 s, 4 s … (TimeProvider) and nothing is marked. The clock moves only when it waits.
        var timers = 0L;
        foreach (var delay in new[] { 1, 2, 4, 8 })
        {
            await _clock.WaitForTimersAsync(timers + 1, Ct); // the time limit of the append
            _clock.Advance(_harness.Options.AppendTimeout);
            timers = await LoggedAsync(1611) + 1;
            await _clock.WaitForTimersAsync(timers, Ct); // the delay
            if (delay < 8)
            {
                _clock.Advance(TimeSpan.FromSeconds(delay));
            }
        }

        _harness.Logs.WithEventId(1611).Select(l => (TimeSpan)l.Properties["Delay"]!)
            .ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)]);
        _harness.Logs.WithEventId(1611).ShouldAllBe(l => (long)l.Properties["Revision"]! == 1L && l.Level == LogLevel.Warning);
        _outbox.SentRevisions.ShouldBeEmpty();
        _harness.Broker.Messages(CfgStream).ShouldBeEmpty();

        // The log is back: both records are published, in order, once; the recovery is logged.
        _harness.Broker.PublishFault = null;
        _clock.Advance(TimeSpan.FromSeconds(8));
        await MarkedAsync(2);
        await HappensAsync(_outbox.IdleAsync); // the round is over
        _harness.Broker.Messages(CfgStream).Select(m => m.Headers["Nats-Msg-Id"])
            .ShouldBe([RegistryOutboxPublisher.RecordId(1).ToString("D"), RegistryOutboxPublisher.RecordId(2).ToString("D")]);
        var caughtUp = _harness.Logs.WithEventId(1612).ShouldHaveSingleItem();
        caughtUp.Properties["First"].ShouldBe(1L);
        caughtUp.Properties["Last"].ShouldBe(2L);
        ((int)caughtUp.Properties["FailedAttempts"]!).ShouldBe(4);
        await StopAsync(publisher);
    }

    [Fact]
    public async Task PIP_U_053_Outbox_publisher_resumes_from_the_oldest_unsent_record()
    {
        // Records 1…3 were sent by the node before it stopped; 4 and 5 were committed while the log was down.
        foreach (var revision in new[] { 1L, 2L, 3L })
        {
            _outbox.Add(revision, sent: true);
        }

        _outbox.Add(4);
        _outbox.Add(5);

        var publisher = Start();
        await MarkedAsync(2);

        _harness.Broker.Messages(CfgStream).Select(m => m.Headers["Nats-Msg-Id"])
            .ShouldBe([RegistryOutboxPublisher.RecordId(4).ToString("D"), RegistryOutboxPublisher.RecordId(5).ToString("D")]);
        _harness.Broker.PublishAttempts.Count.ShouldBe(2);
        await StopAsync(publisher);
    }

    [Fact]
    public async Task PIP_U_054_Outbox_record_marked_sent_only_after_ack_and_duplicate_after_crash_stored_once()
    {
        // The acknowledgement is held back: the record is in the log but not yet marked.
        var ackGate = new TaskCompletionSource();
        _harness.Broker.AckGate = ackGate.Task;
        var markedTooEarly = false;
        _outbox.OnMark = () => markedTooEarly |= !ackGate.Task.IsCompleted;
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _harness.Broker.PublishFault = (_, _) =>
        {
            sent.TrySetResult();
            return PublishFault.None;
        };
        _outbox.Add(1);
        var publisher = Start();
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        _harness.Broker.Messages(CfgStream).Count.ShouldBe(1); // the broker answers once it has stored the message
        _outbox.SentRevisions.ShouldBeEmpty();

        ackGate.SetResult();
        _harness.Broker.AckGate = null;
        await MarkedAsync(1);
        markedTooEarly.ShouldBeFalse("only after the acknowledgement");
        await StopAsync(publisher);

        // The node crashed after the log acknowledged revision 2 but before the mark was stored: after the restart the
        // record is published again with the same id, and the log keeps one copy.
        var r2 = _outbox.Add(2);
        var envelope = Publisher().Envelope(r2);
        (await _harness.Writer.AppendGlobalAsync(LogStream.Cfg, envelope, Ct)).ShouldBe(2L);
        _outbox.Unmark(2);

        var restarted = Start();
        await MarkedAsync(1);
        _harness.Broker.PublishAttempts.Count(a => a.MessageId == envelope.Id.ToString("D")).ShouldBe(2);
        _harness.Broker.Messages(CfgStream).Select(m => m.Sequence).ShouldBe([1L, 2L]);
        await StopAsync(restarted);
    }

    [Fact]
    public async Task PIP_U_055_Outbox_record_refused_by_the_log_is_skipped_and_logged()
    {
        // A hand-built row (the registry refuses such batches before commit since T1.09c, REG §6): 15,000 changes make a
        // body above the 1 MB message limit, so the log can never store it. The publisher's skip is defence in depth.
        var oversize = _outbox.Add(1, changes: 15_000);
        new RegistryRecordLimit(_harness.Registry, _harness.Options).Measure(oversize).ShouldBeGreaterThan(_harness.Options.MaxMessageSize);
        _outbox.Add(2);
        var publisher = Start();

        await MarkedAsync(2);
        _harness.Broker.Messages(CfgStream).Select(m => m.Headers["Nats-Msg-Id"]).ShouldBe([RegistryOutboxPublisher.RecordId(2).ToString("D")]);
        var skipped = _harness.Logs.WithEventId(1613).ShouldHaveSingleItem();
        skipped.Level.ShouldBe(LogLevel.Error);
        skipped.Properties["Revision"].ShouldBe(1L);
        skipped.Properties["Code"].ShouldBe(PipelineErrors.RecordTooLargeCode);
        await StopAsync(publisher);
    }

    [Fact]
    public async Task PIP_U_056_Outbox_sent_records_pruned_after_retention_once_per_interval_and_database_faults_retried()
    {
        // The clock is advanced by exactly one poll interval at a time, once the publisher armed its poll timer: a longer
        // advance would also fire the timer armed by the round it triggered.
        var poll = _harness.Options.OutboxPollInterval = TimeSpan.FromMinutes(5);
        var start = _clock.GetUtcNow();
        _outbox.Add(1, sent: true);
        var publisher = Start();

        // An idle round is one read followed by one armed poll timer, so the timer of the last read is timer number Reads.
        async Task PollAsync(TimeSpan? advance = null)
        {
            var reads = _outbox.Reads;
            await _clock.WaitForTimersAsync(reads, Ct);
            _clock.Advance(advance ?? poll);

            // The round is over once the next poll timer is armed (after the read and the prune check).
            await HappensAsync(_outbox.IdleAsync);
            await _clock.WaitForTimersAsync(reads + 1, Ct);
        }

        // Idle: the first round prunes sent records older than the retention (24 h): nothing to delete yet.
        // The signal of the record added above ends the first wait at once.
        await HappensAsync(_outbox.IdleAsync);
        await HappensAsync(_outbox.IdleAsync);
        _outbox.PruneThresholds.Count.ShouldBe(1);
        _outbox.PruneThresholds[0].ShouldBe(start - _harness.Options.OutboxSentRetention);
        _outbox.Revisions.ShouldBe([1L]);

        // Polls keep running, but the next prune waits for the prune interval (1 h).
        for (var round = 1; round <= 11; round++)
        {
            await PollAsync();
            _outbox.PruneThresholds.Count.ShouldBe(1, $"round {round}");
        }

        await PollAsync();
        _clock.GetUtcNow().ShouldBe(start + _harness.Options.OutboxPruneInterval);
        _outbox.PruneThresholds.Count.ShouldBe(2);
        _outbox.PruneThresholds[1].ShouldBe(_clock.GetUtcNow() - _harness.Options.OutboxSentRetention);
        _outbox.Revisions.ShouldBe([1L]);

        // 25 h after it was sent, the record is deleted.
        _harness.Options.OutboxPollInterval = TimeSpan.FromHours(24);
        await PollAsync(poll);
        await PollAsync(TimeSpan.FromHours(24));
        _outbox.PruneThresholds.Count.ShouldBe(3);
        _outbox.Revisions.ShouldBeEmpty();

        // A database fault is logged and retried with back-off (1 s, 2 s, …); the publisher survives and goes on when the
        // database is back.
        _outbox.Fault = new InvalidOperationException("injected: database down");
        var reads = _outbox.Reads;
        await _clock.WaitForTimersAsync(reads, Ct);
        _clock.Advance(TimeSpan.FromHours(24));
        await LoggedAsync(1614);
        await _clock.WaitForTimersAsync(reads + 1, Ct); // the retry delay
        _clock.Advance(TimeSpan.FromSeconds(1));
        await LoggedAsync(1614);
        await _clock.WaitForTimersAsync(reads + 2, Ct);
        _harness.Logs.WithEventId(1614).Select(l => (TimeSpan)l.Properties["Delay"]!).ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]);
        _harness.Logs.WithEventId(1614).ShouldAllBe(l => l.Level == LogLevel.Warning && l.Exception is InvalidOperationException);

        _outbox.Fault = null;
        _outbox.Add(2);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await MarkedAsync(1);
        _harness.Broker.Messages(CfgStream).Count.ShouldBe(1);
        await StopAsync(publisher);
    }

    [Fact]
    public async Task PIP_U_059_Outbox_publisher_runs_only_while_the_lease_is_held_and_stops_cleanly_when_it_is_lost()
    {
        _gate = new FakeLeaseGate();
        _outbox.Add(1);
        var publisher = Start();

        // Not held: nothing is read or published, whatever the time.
        await HappensAsync(_gate.AskedAsync);
        _clock.Advance(_harness.Options.OutboxPollInterval * 3);
        await Task.Yield();
        _outbox.Reads.ShouldBe(0);
        _harness.Broker.PublishAttempts.ShouldBeEmpty();
        _gate.Waits.ShouldBe([RegistryOutboxPublisher.LeaseName]);

        // The clock stands still: one that runs on while the publisher works lets its time limits pass, and it retries.
        _gate.Grant();
        await HappensAsync(_outbox.MarkedAsync);

        // Lost: the loop stops (1615) and waits for the lease again; a new record stays unsent.
        _gate.Revoke();
        await HappensAsync(_gate.AskedAsync);
        _harness.Logs.WithEventId(1615).ShouldHaveSingleItem().Properties["Lease"].ShouldBe(RegistryOutboxPublisher.LeaseName);
        _outbox.Add(2);
        var reads = _outbox.Reads;
        _clock.Advance(_harness.Options.OutboxPollInterval * 3);
        await Task.Yield();
        _outbox.Reads.ShouldBe(reads);
        _outbox.SentRevisions.ShouldBe([1L]);

        // Held again: publishing resumes from the oldest unsent record; stopping the node ends the run without error.
        _gate.Grant();
        await HappensAsync(_outbox.MarkedAsync);
        _harness.Broker.Messages(CfgStream).Select(m => m.Headers["Nats-Msg-Id"]).ShouldBe([RegistryOutboxPublisher.RecordId(1).ToString("D"), RegistryOutboxPublisher.RecordId(2).ToString("D")]);
        await StopAsync(publisher);
        publisher.Run.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task PIP_U_060_Record_limit_measures_the_published_message_exactly()
    {
        // Published under a W3C activity, so the header block carries traceparent: the largest message the publisher sends.
        using var activity = new Activity("outbox-test");
        activity.SetIdFormat(ActivityIdFormat.W3C);
        activity.Start();
        var limit = new RegistryRecordLimit(_harness.Registry, _harness.Options);
        limit.MaxBytes.ShouldBe(_harness.Options.MaxMessageSize);

        // One byte over the limit: the log refuses it.
        var first = _outbox.Add(1, changes: 200);
        var size = limit.Measure(first);
        _harness.Options.MaxMessageSize = size - 1;
        var publisher = Start();
        await MarkedAsync(1);
        _harness.Logs.WithEventId(1613).ShouldHaveSingleItem().Properties["Code"].ShouldBe(PipelineErrors.RecordTooLargeCode);
        _harness.Broker.Messages(CfgStream).ShouldBeEmpty();

        // Exactly at the limit: stored, with the traceparent header the measure accounts for.
        // The limit is raised before the record is added: Add signals the running publisher, which may read the options at once.
        _harness.Options.MaxMessageSize = size;
        var second = _outbox.Add(2, changes: 200);
        limit.Measure(second).ShouldBe(size);
        await MarkedAsync(1);
        var stored = _harness.Broker.Messages(CfgStream).ShouldHaveSingleItem();
        stored.Headers.ShouldContainKey("traceparent");
        stored.Headers["Nats-Msg-Id"].ShouldBe(RegistryOutboxPublisher.RecordId(2).ToString("D"));
        await StopAsync(publisher);
    }

    /// <summary>Waits for a signal of the publisher; a slow thread only makes the test slower.</summary>
    private static Task HappensAsync(Func<CancellationToken, Task> signal) => signal(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

    /// <summary>Waits until so many more records are marked as sent.</summary>
    private async Task MarkedAsync(int records)
    {
        for (var i = 0; i < records; i++)
        {
            await HappensAsync(_outbox.MarkedAsync);
        }
    }

    /// <summary>Waits until the publisher writes the next line of this kind.</summary>
    /// <returns>How many timers there were at that moment: the delay after it is the next one.</returns>
    private Task<long> LoggedAsync(int eventId) => _log.LoggedAsync(eventId, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

    private RegistryOutboxPublisher Publisher() => new(
        _outbox,
        _harness.Writer,
        _harness.Registry,
        _harness.Options,
        _harness.Time,
        _harness.Metrics,
        _gate ?? (ILeaseGate)new AlwaysHeldLeaseGate(),
        _log);

    private (RegistryOutboxPublisher Publisher, Task Run, CancellationTokenSource Stop) Start()
    {
        var publisher = Publisher();
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var run = publisher.RunAsync(stop.Token);
        _running.Add(run);
        return (publisher, run, stop);
    }

    private static async Task StopAsync((RegistryOutboxPublisher Publisher, Task Run, CancellationTokenSource Stop) running)
    {
        await running.Stop.CancelAsync();
        await running.Run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        running.Stop.Dispose();
        running.Publisher.Dispose();
    }

    /// <summary>Passes the lines of the publisher on and signals each of them.</summary>
    private sealed class SignallingLogger(ILogger<RegistryOutboxPublisher> inner, TestClock clock) : ILogger<RegistryOutboxPublisher>
    {
        private readonly ConcurrentDictionary<int, Channel<long>> _lines = new();

        public Task<long> LoggedAsync(int eventId, CancellationToken ct) => Lines(eventId).Reader.ReadAsync(ct).AsTask();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
            Lines(eventId.Id).Writer.TryWrite(clock.TimersCreated);
        }

        private Channel<long> Lines(int eventId) => _lines.GetOrAdd(eventId, _ => Channel.CreateUnbounded<long>());
    }
}
