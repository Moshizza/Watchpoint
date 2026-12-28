using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Xunit;
using AlarmActor = Watchpoint.Alarms.Contracts.AlarmActor;

namespace Watchpoint.Alarms.Tests;

/// <summary>Notifications read from the log (spec ALM §14.1): the notifier over scripted consumers, inline partitions and a store that remembers ids.</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class NotifierTests : IAsyncDisposable
{
    private static readonly DateTimeOffset _t0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly AlarmActor _op = new(UserId.New(), SessionId.New(), ClientKindOfTests);
    private static readonly UserGroupId _guards = UserGroupId.New();
    private readonly Harness _h = new();
    private readonly RuleSet _rules = new();
    private readonly FakePartitions _partitions = new(_t0);
    private readonly FakeTimeProvider _time = new(_t0);
    private readonly RecordingHook _hook = new();
    private readonly ScriptedLog _log = new();
    private readonly LogCollector _logs = new();
    private readonly ILoggerFactory _loggers;
    private readonly AlarmMetrics _metrics = new();
    private readonly ILogRecordTypeRegistry _registry;
    private readonly AlarmRecordCodec _codec;
    private readonly AlarmRuntime _runtime;
    private readonly NoteOperations _operations;
    private readonly List<AlarmNotifier> _started = [];

    public NotifierTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWatchpointPipeline(new ConfigurationBuilder().Build());
        _registry = services.BuildServiceProvider().GetRequiredService<ILogRecordTypeRegistry>();
        _codec = new AlarmRecordCodec(_registry);
        _codec.Register();
        _loggers = LoggerFactory.Create(b => b.AddProvider(_logs));
        _runtime = new AlarmRuntime(_rules, _codec, _registry, notifications: _hook);
        _operations = new NoteOperations(new AlarmNoteHandler(_runtime, _time), _partitions);
    }

    private const Watchpoint.Identity.Contracts.ClientKind ClientKindOfTests = Watchpoint.Identity.Contracts.ClientKind.Web;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var notifier in _started)
        {
            await StopAsync(notifier);
        }

        _loggers.Dispose();
        _logs.Dispose();
        _metrics.Dispose();
        _runtime.Dispose();
    }

    [Fact]
    public async Task ALM_U_214_Notifications_go_out_from_the_log_and_are_acknowledged_once_stored()
    {
        var rule = Use(Notify(AlarmActionOn.Raised, """{ "channels": ["email"] }"""), Notify(AlarmActionOn.Acknowledged, "{}"));
        var alarm = Raise(rule, Ids.D1);
        Lifecycle(alarm, l => l.Acknowledge(alarm.Id, _op, _t0.AddSeconds(5)));
        var notifier = await StartAsync();

        _hook.Sent.ShouldBeEmpty("nothing is sent before the record is in the log");
        _log.Append(_partitions.Records);
        await WaitAsync(() => _log.Acknowledged == 2);

        _hook.Sent.Select(n => (n.Alarm.Id, n.On, n.Reason, n.At)).ShouldBe(
            [(alarm.Id, AlarmActionOn.Raised, "action", _t0), (alarm.Id, AlarmActionOn.Acknowledged, "action", _t0.AddSeconds(5))]);
        _hook.Sent[0].Parameters!.Value.GetProperty("channels")[0].GetString().ShouldBe("email");
        _hook.Sent[0].Alarm.State.ShouldBe(AlarmState.Active, "the alarm as it was, not as it is now");
        _hook.Sent.ShouldAllBe(n => !n.Late);
        await WaitAsync(() => Executed().Count == 2);
        Executed().Select(d => (d.GetProperty("action").GetInt32(), d.GetProperty("on").GetString(), d.GetProperty("kind").GetString(), d.GetProperty("outcome").GetString()))
            .ShouldBe([(0, "raised", "notify", "succeeded"), (1, "acknowledged", "notify", "succeeded")], ignoreOrder: true);

        // The line on the timeline is a record as well: it asks for nothing.
        notifier.Behind.ShouldBe(TimeSpan.Zero);
        _log.Append(_partitions.Records);
        await Task.Yield();
        _hook.Sent.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ALM_U_215_A_store_that_is_away_holds_the_records_and_a_node_that_stops_leaves_them_to_the_next()
    {
        var rule = Use(Notify(AlarmActionOn.Raised, "{}"));
        Raise(rule, Ids.D1);
        Raise(rule, Ids.D2);
        _hook.Fails = _ => new InvalidOperationException("the database is away");
        var first = await StartAsync();
        _log.Append(_partitions.Records);
        await WaitAsync(() => _hook.Tries >= 2);
        _time.Advance(TimeSpan.FromMinutes(5));

        // The second try counts before the notifier waits: the clock goes on until its wait has begun and ended.
        await AdvanceUntilAsync(() => _hook.Tries >= 4);

        _hook.Sent.ShouldBeEmpty();
        _log.Acknowledged.ShouldBe(0);
        first.Behind!.Value.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(5));

        // The node stops after one of the two was stored, before it acknowledged.
        var stored = 0;
        _hook.Fails = _ => Interlocked.Increment(ref stored) == 1 ? null : new InvalidOperationException("the node dies");
        await AdvanceUntilAsync(() => _hook.Sent.Count == 1);
        await StopAsync(first);
        first.Behind.ShouldBeNull("another node reads");
        _log.Acknowledged.ShouldBe(0);

        _hook.Fails = _ => null;
        await StartAsync();
        await WaitAsync(() => _log.Acknowledged == 2);
        _hook.Sent.Select(n => n.Alarm.Source.Device).ShouldBe([Ids.D1, Ids.D2], ignoreOrder: true);
        _hook.Sent.Select(n => n.Id).ShouldBeUnique();
    }

    [Fact]
    public async Task ALM_U_216_The_record_decides_what_was_decided_when_the_alarm_changed()
    {
        _hook.Policy = "criticalOnly";
        var rule = Use([Notify(AlarmActionOn.Raised, """{ "template": "old" }"""), Notify(AlarmActionOn.Escalated, "{}")],
            [new EscalationStep(TimeSpan.FromMinutes(1), EscalationWhen.NotAcknowledged, 100, [_guards], false, null)]);
        var alarm = Raise(rule, Ids.D1);
        _runtime.Tick(new FakeEmitter(Partitioning.Of(Ids.D1), _t0.AddMinutes(1), _partitions.Records));

        // Before the records are read: the maintenance is over, the alarm acknowledged, the rule gone.
        _hook.Policy = null;
        Lifecycle(alarm, l => l.Acknowledge(alarm.Id, _op, _t0.AddMinutes(2)));
        _rules.Replace(RuleIndex.Empty, new HashSet<AlarmRuleId>());
        await StartAsync();
        _log.Append(_partitions.Records);
        await WaitAsync(() => _hook.Sent.Count == 3);

        _hook.Sent.ShouldAllBe(n => n.Policy == "criticalOnly");
        var raised = _hook.Sent.Single(n => n.On == AlarmActionOn.Raised);
        (raised.Parameters!.Value.GetProperty("template").GetString(), raised.Alarm.Priority, raised.Alarm.EscalationLevel).ShouldBe(("old", 400, 0));
        var step = _hook.Sent.Single(n => n.Reason == "escalated");
        step.UserGroups.ShouldBe([_guards]);
        (step.Alarm.Priority, step.Alarm.EscalationLevel, step.Alarm.State).ShouldBe((100, 1, AlarmState.Active));
        _hook.Sent.ShouldContain(n => n.Reason == "action" && n.On == AlarmActionOn.Escalated);
    }

    [Fact]
    public async Task ALM_U_217_Critical_alarms_do_not_wait_behind_a_flood()
    {
        var rule = Use(Notify(AlarmActionOn.Raised, "{}"));
        for (var i = 0; i < 500; i++)
        {
            Raise(rule, DeviceId.New());
        }

        var critical = Raise(rule, Ids.D1, priority: 10);
        await StartAsync(new AlarmNotifierOptions(TimeSpan.FromHours(1)) { Parallel = 1 });
        _log.Append(_partitions.Records);
        await WaitAsync(() => _log.Acknowledged == 501);

        _hook.Sent[0].Alarm.Id.ShouldBe(critical.Id);
        _hook.Sent.Count.ShouldBe(501);
    }

    [Fact]
    public async Task ALM_U_218_After_a_long_stop_open_alarms_are_sent_as_late_and_closed_ones_only_noted()
    {
        var rule = Use(Notify(AlarmActionOn.Raised, "{}"));
        var (open, closed) = (Raise(rule, Ids.D1), Raise(rule, Ids.D2));
        Lifecycle(closed, l => l.Acknowledge(closed.Id, _op, _t0.AddMinutes(1)));
        _runtime.Handle(Emitter(Ids.D2), [new AlarmRequest.Resolve(rule.Id, Ids.D2, _t0.AddMinutes(2), false)]);
        _runtime.Find(closed.Id)!.IsOpen.ShouldBeFalse();
        _time.Advance(TimeSpan.FromMinutes(61));

        await StartAsync();
        _log.Append(_partitions.Records);
        await WaitAsync(() => _log.Acknowledged > 0);

        var sent = _hook.Sent.ShouldHaveSingleItem();
        (sent.Alarm.Id, sent.Late, sent.At).ShouldBe((open.Id, true, _t0));
        _hook.Skipped.ShouldHaveSingleItem().Why.ShouldBe(AlarmNotificationSkip.Outdated);
        await WaitAsync(() => Executed().Count == 2);
        Executed().Select(d => d.GetProperty("outcome").GetString()).ShouldBe(["succeeded", "outdated"], ignoreOrder: true);
    }

    [Fact]
    public async Task ALM_U_219_A_replaced_log_read_again_sends_and_notes_nothing_twice()
    {
        var rule = Use(Notify(AlarmActionOn.Raised, "{}"));
        Raise(rule, Ids.D1);
        var closed = Raise(rule, Ids.D2);
        var identity = new Replaced();
        var notifier = await StartAsync(identity: identity);
        _log.Append(_partitions.Records);
        await WaitAsync(() => _log.Acknowledged == 2 && Executed().Count == 2);

        // PIP §5.6: the restored stream is read from its start, hours later.
        Lifecycle(closed, l => l.Acknowledge(closed.Id, _op, _t0.AddMinutes(1)));
        _runtime.Handle(Emitter(Ids.D2), [new AlarmRequest.Resolve(rule.Id, Ids.D2, _t0.AddMinutes(2), false)]);
        _time.Advance(TimeSpan.FromHours(3));
        identity.At = _time.GetUtcNow();
        _hook.Fails = _ => new InvalidOperationException("held to look at the lag");
        _log.Rewind();
        await WaitAsync(() => _hook.Tries > 2);
        notifier.Behind.ShouldBe(TimeSpan.Zero, "records of before the replacement are no lag");
        _hook.Fails = _ => null;
        await AdvanceUntilAsync(() => _log.Acknowledged == 2);

        _hook.Sent.Count.ShouldBe(2);
        _hook.Skipped.ShouldBeEmpty();
        Executed().Count.ShouldBe(2);
    }

    [Fact]
    public async Task ALM_U_220_A_notification_that_is_refused_every_time_is_given_up_said_and_holds_up_nothing()
    {
        var rule = Use(Notify(AlarmActionOn.Raised, "{}"));
        var (bad, good) = (Raise(rule, Ids.D1), Raise(rule, Ids.D2));
        _hook.Fails = n => n.Alarm.Id == bad.Id ? new AlarmNotificationRefusedException("wrong") : null;
        await StartAsync();
        _log.Append([.. _partitions.Records, new LogEnvelope(Guid.NewGuid(), "alarm.raised", _t0, null, 0, null, null, RecordOrigin.System, RecordCorrelation.None, JsonDocument.Parse("""{ "notify": 5 }""").RootElement.Clone())]);
        await WaitAsync(() => _hook.Sent.Count == 1);
        _hook.Sent[0].Alarm.Id.ShouldBe(good.Id);
        await AdvanceUntilAsync(() => _log.Acknowledged == 3);

        var skipped = _hook.Skipped.ShouldHaveSingleItem();
        (skipped.Notification.Alarm.Id, skipped.Why).ShouldBe((bad.Id, AlarmNotificationSkip.Impossible));
        _logs.WithEventId(2649).Count().ShouldBe(3);
        _logs.WithEventId(2650).ShouldHaveSingleItem();
        await WaitAsync(() => Executed().Count == 2);
        Executed().ShouldContain(d => d.GetProperty("outcome").GetString() == "failed" && d.GetProperty("error").GetString() == AlarmErrors.ActionFailed);
    }

    [Fact]
    public async Task ALM_U_223_A_notification_that_can_neither_be_stored_nor_given_up_in_the_store_does_not_stop_the_others()
    {
        var rule = Use(Notify(AlarmActionOn.Raised, "{}"));
        var bad = Raise(rule, Ids.D1);
        _hook.Fails = n => n.Alarm.Id == bad.Id ? new AlarmNotificationRefusedException("wrong") : null;
        _hook.SkipFails = _ => new AlarmNotificationRefusedException("wrong as well");
        await StartAsync();
        _log.Append(_partitions.Records);
        await AdvanceUntilAsync(() => _log.Acknowledged == 1);

        var next = Raise(rule, Ids.D2);
        _log.Append(_partitions.Records);
        await WaitAsync(() => _log.Acknowledged == 2 && Executed().Count == 2);
        _hook.Sent.ShouldHaveSingleItem().Alarm.Id.ShouldBe(next.Id);
        // The lines are of two partitions: either can be written first.
        Executed().Select(d => d.GetProperty("outcome").GetString()).ShouldBe(["failed", "succeeded"], ignoreOrder: true);
        _logs.WithEventId(2649).Count().ShouldBe(4);
    }

    [Fact]
    public async Task ALM_U_221_A_partition_without_owner_holds_up_no_message_and_its_line_is_written_later()
    {
        var rule = Use(Notify(AlarmActionOn.Raised, "{}"));
        Raise(rule, Ids.D1);
        var away = true;
        _operations.Refuses = () => away;
        await StartAsync();
        _log.Append(_partitions.Records);
        await WaitAsync(() => _log.Acknowledged == 1 && _operations.Tries > 0);
        _hook.Sent.Count.ShouldBe(1);
        Executed().ShouldBeEmpty();

        away = false;
        await AdvanceUntilAsync(() => Executed().Count == 1);
        _operations.Ids.ShouldHaveSingleItem("the same operation each time");
    }

    [Fact]
    public async Task ALM_U_222_Records_that_ask_for_nothing_are_passed_over()
    {
        var rule = Use(Notify(AlarmActionOn.Closed, "{}"));
        Raise(rule, Ids.D1); // As every record of before this version: without the part.
        await StartAsync();
        _log.Append(_partitions.Records);
        await WaitAsync(() => _log.Acknowledged == 1);
        _hook.Tries.ShouldBe(0);
    }

    private static AlarmActionSpec Notify(AlarmActionOn on, string parameters)
    {
        using var json = JsonDocument.Parse(parameters);
        return new AlarmActionSpec(on, AlarmActionKind.Notify, json.RootElement.Clone());
    }

    private AlarmRule Use(params AlarmActionSpec[] actions) => Use(actions, []);

    private AlarmRule Use(IReadOnlyList<AlarmActionSpec> actions, IReadOnlyList<EscalationStep> steps)
    {
        var rule = Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Manual()), key: "door.forced") with { Priority = 400, Actions = actions, Escalation = steps };
        _h.Load(rule);
        _rules.Replace(RuleIndex.Build(_h.IndexRules));
        return rule;
    }

    private FakeEmitter Emitter(DeviceId device) => new(Partitioning.Of(device), _t0, _partitions.Records);

    private Alarm Raise(AlarmRule rule, DeviceId device, int priority = 400)
    {
        _runtime.Handle(Emitter(device), [new AlarmRequest.Raise(rule.Id, device, _t0, false, priority, "event")]);
        return _runtime.Partition(Partitioning.Of(device)).All.Single(a => a.Source.Device == device && a.IsOpen);
    }

    private void Lifecycle(Alarm alarm, Func<AlarmLifecycle, Watchpoint.Kernel.Results.Result<IReadOnlyList<AlarmTransition>>> act) =>
        _runtime.Publish(Emitter(alarm.Source.Device!.Value), act(_runtime.Partition(alarm.Partition)).Value);

    private List<JsonElement> Executed()
    {
        lock (_partitions.Records)
        {
            return [.. _partitions.Records.Where(r => r.Kind == "alarm.actionExecuted").Select(r => new LogRecord(1, r).BodyAs<AlarmTransitionBody>(_registry).Detail!.Value)];
        }
    }

    private async Task<AlarmNotifier> StartAsync(AlarmNotifierOptions? options = null, IEventLogIdentity? identity = null)
    {
        var notifier = new AlarmNotifier(_log, _registry, _hook, _runtime, _operations, new AlwaysHeldLeaseGate(), _time, _metrics, options ?? AlarmNotifierOptions.Default,
            _loggers.CreateLogger<AlarmNotifier>(), identity);
        _started.Add(notifier);
        await notifier.StartAsync(Ct);
        return notifier;
    }

    private static async Task StopAsync(AlarmNotifier notifier)
    {
        await notifier.StopAsync(CancellationToken.None);
        notifier.Dispose();
    }

    private static Task WaitAsync(Func<bool> condition) => Eventually.UntilAsync(condition, TimeSpan.FromSeconds(20), ct: Ct);

    private Task AdvanceUntilAsync(Func<bool> condition) => Eventually.UntilAsync(() =>
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        return condition();
    }, TimeSpan.FromSeconds(20), ct: Ct);

    /// <summary>One stream with one durable position; the system stream stays empty.</summary>
    private sealed class ScriptedLog : ILogConsumerFactory
    {
        private readonly Lock _gate = new();
        private readonly List<LogRecord> _records = [];
        private volatile int _acknowledged;

        public int Acknowledged => _acknowledged;

        public void Append(IEnumerable<LogEnvelope> records)
        {
            // The notifier writes its notes to the same list from its own thread.
            LogEnvelope[] written;
            lock (records)
            {
                written = [.. records];
            }

            lock (_gate)
            {
                foreach (var record in written.Where(r => _records.All(k => k.Envelope.Id != r.Id) && r.Kind != "alarm.actionExecuted").ToList())
                {
                    _records.Add(new LogRecord(_records.Count + 1, record));
                }
            }
        }

        public void Rewind() => _acknowledged = 0;

        public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options)
        {
            options.MaxDeliver.ShouldBe(int.MaxValue, "no batch is ever dropped");
            return new Consumer(this, stream == LogStream.Log);
        }

        public IAsyncEnumerable<LogFollowerBatch> FollowAsync(LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval, CancellationToken ct) =>
            throw new NotSupportedException();

        private sealed class Consumer(ScriptedLog log, bool filled) : ILogConsumer
        {
            public async IAsyncEnumerable<LogRecordBatch> ReadBatchesAsync([EnumeratorCancellation] CancellationToken ct)
            {
                while (true)
                {
                    List<LogRecord> next;
                    lock (log._gate)
                    {
                        next = filled ? [.. log._records.Skip(log._acknowledged)] : [];
                    }

                    if (next.Count > 0)
                    {
                        var upTo = log._acknowledged + next.Count;
                        yield return new LogRecordBatch(next, _ =>
                        {
                            log._acknowledged = upTo;
                            return ValueTask.CompletedTask;
                        });
                        continue;
                    }

                    ct.ThrowIfCancellationRequested();
                    using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(5), TimeProvider.System);
                    await poll.WaitForNextTickAsync(ct);
                }
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class NoteOperations(AlarmNoteHandler handler, FakePartitions partitions) : IPartitionOperations
    {
        private int _tries;

        public ConcurrentDictionary<Guid, bool> Seen { get; } = new();

        public ICollection<Guid> Ids => Seen.Keys;

        public int Tries => _tries;

        public Func<bool> Refuses { get; set; } = () => false;

        public Task<PartitionOperationResult> InvokeAsync(int partition, string name, Guid id, ReadOnlyMemory<byte> request, CancellationToken ct)
        {
            name.ShouldBe(handler.Name);
            Seen[id] = true;
            Interlocked.Increment(ref _tries);
            if (Refuses())
            {
                throw new PipelineException(PipelineErrors.PartitionNotOwned(partition));
            }

            lock (partitions.Records)
            {
                var answer = handler.Run(new FakeEmitter(partition, partitions.Now, partitions.Records),
                    new PartitionOperation(id, request, partitions.Records.Select(r => r.Id).ToHashSet()));
                return Task.FromResult(new PartitionOperationResult(answer.Body, true));
            }
        }
    }

    private sealed class Replaced : IEventLogIdentity
    {
        public DateTimeOffset? At { get; set; }

        public IReadOnlyList<LogReplacement> Unacknowledged => [];

        public Task StartWatchingAsync(CancellationToken ct) => Task.CompletedTask;

        public Task StopWatchingAsync() => Task.CompletedTask;

        public int Generation(LogStream stream) => At is null ? 0 : 1;

        public DateTimeOffset? ReplacedAt(LogStream stream) => At;

        public long ResumeFrom(LogStream stream) => 1;

        public long? Stream(LogStream stream) => null;

        public ValueTask<int> CheckAsync(LogStream stream, LogAnchor? seen, CancellationToken ct) => ValueTask.FromResult(Generation(stream));

        public Task<bool> AcknowledgeAsync(string stream, int generation, string by, CancellationToken ct) => Task.FromResult(false);
    }
}
