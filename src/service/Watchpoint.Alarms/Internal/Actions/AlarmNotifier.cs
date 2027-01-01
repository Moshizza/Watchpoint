using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;

using AlarmActor = Watchpoint.Alarms.Contracts.AlarmActor;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>Settings of the notifier (section <c>Alarms</c>).</summary>
/// <param name="MaxAge">After how long a notification of a closed alarm is no longer sent (<c>Alarms:NotifyMaxAge</c>).</param>
internal sealed record AlarmNotifierOptions(TimeSpan MaxAge)
{
    public static AlarmNotifierOptions Default { get; } = new(TimeSpan.FromHours(1));

    /// <summary>Gets the records read at once. The most urgent of them go first, so it is large.</summary>
    public int Batch { get; init; } = 2000;

    /// <summary>Gets how many alarms are handled side by side.</summary>
    public int Parallel { get; init; } = 4;
}

/// <summary>
/// Sends the notifications of alarms (spec ALM §14.1): reads the records of the log that ask for one and hands them to NOT, which stores the
/// messages; only then is a record acknowledged. A node that stops, a takeover and a database that is away are the same case: the records come
/// again, and the id of the notification keeps them from being sent twice. One node of a cluster reads.
/// </summary>
internal sealed class AlarmNotifier(
    ILogConsumerFactory consumers,
    ILogRecordTypeRegistry registry,
    IAlarmNotificationHook hook,
    AlarmRuntime runtime,
    IPartitionOperations operations,
    ILeaseGate gate,
    TimeProvider time,
    AlarmMetrics metrics,
    AlarmNotifierOptions options,
    ILogger<AlarmNotifier> logger,
    IEventLogIdentity? identity = null) : BackgroundService, IAlarmNotifierStatus
{
    /// <summary>The lease of the node that reads.</summary>
    public const string LeaseName = "alarm-notifications";

    /// <summary>The outcome of a notification that came too late to be of use.</summary>
    public const string Outdated = "outdated";

    /// <summary>How often a notification is refused before it is given up, and said to have reached nobody.</summary>
    private const int MaxRefusals = 3;

    private static readonly TimeSpan _delayMin = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _delayMax = TimeSpan.FromSeconds(15);

    /// <summary>How long the line on the timeline of the alarm is tried, e.g. while its partition moves to another node.</summary>
    private static readonly TimeSpan _noteFor = TimeSpan.FromMinutes(10);

    private static readonly (string Name, LogStream Stream)[] _streams = [("alm-notify", LogStream.Log), ("alm-notify-sys", LogStream.Sys)];

    private static readonly string[] _kinds = ["alarm.raised", "alarm.acknowledged", "alarm.resolved", "alarm.closed", "alarm.escalated"];

    private readonly Channel<(int Partition, Guid Id, AlarmNote Note)> _notes = Channel.CreateUnbounded<(int, Guid, AlarmNote)>();
    private readonly ConcurrentDictionary<LogStream, DateTimeOffset> _waiting = new();
    private volatile bool _reads;

    /// <inheritdoc />
    public TimeSpan? Behind
    {
        get
        {
            if (!_reads)
            {
                return null;
            }

            // What was written before the log was replaced is read a second time (PIP §5.6): its age is no lag.
            var oldest = _waiting.Where(w => !(identity?.ReplacedAt(w.Key) > w.Value)).Select(w => (DateTimeOffset?)w.Value).Min();
            return oldest is { } ts && time.GetUtcNow() - ts is { Ticks: > 0 } behind ? behind : TimeSpan.Zero;
        }
    }

    /// <summary>Stores the notifications of records of one stream, the most urgent alarms first; returns when all of them are stored.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="records">The records, in the order of the log.</param>
    /// <param name="ct">Cancels.</param>
    /// <returns>A task.</returns>
    public async Task ProcessAsync(LogStream stream, IReadOnlyList<LogRecord> records, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(records);
        // The notifications of one alarm stay in order; the alarms are independent.
        IReadOnlyList<Line> lines = [.. records.SelectMany(Read).GroupBy(n => n.Notification.Alarm.Id).Select(g => new Line([.. g])).OrderBy(l => l.Priority)];
        if (lines.Count == 0)
        {
            return;
        }

        _waiting[stream] = records[0].Envelope.Ts;
        var delay = _delayMin;
        while (true)
        {
            await Parallel.ForEachAsync(lines, new ParallelOptions { MaxDegreeOfParallelism = options.Parallel, CancellationToken = ct }, StoreAsync).ConfigureAwait(false);
            lines = [.. lines.Where(l => !l.Done)];
            if (lines.Count == 0)
            {
                break;
            }

            await Task.Delay(delay, time, ct).ConfigureAwait(false);
            delay = Next(delay);
        }

        _waiting.TryRemove(stream, out _);
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(ReadAsync(stoppingToken), WriteNotesAsync(stoppingToken));

    private static TimeSpan Next(TimeSpan delay) => delay + delay < _delayMax ? delay + delay : _delayMax;

    private async Task ReadAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var lost = await gate.WaitUntilHeldAsync(LeaseName, stoppingToken).ConfigureAwait(false);
                using var held = CancellationTokenSource.CreateLinkedTokenSource(lost, stoppingToken);
                _reads = true;
                await Task.WhenAll(_streams.Select(s => FollowAsync(s.Name, s.Stream, held.Token))).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The node stops, or another one reads from here on.
            }
            finally
            {
                _reads = false;
                _waiting.Clear();
            }
        }
    }

    private async Task FollowAsync(string name, LogStream stream, CancellationToken ct)
    {
        var delay = _delayMin;
        while (true)
        {
            try
            {
                // Never dropped: a record that cannot be handled is given up one by one, and said.
                await using var consumer = consumers.CreateDurable(name, stream, _kinds, new LogConsumerOptions(options.Batch, null, TimeSpan.FromMinutes(10), int.MaxValue));
                await foreach (var batch in consumer.ReadBatchesAsync(ct).ConfigureAwait(false))
                {
                    await ProcessAsync(stream, batch.Records, ct).ConfigureAwait(false);
                    await AcknowledgeAsync(batch, ct).ConfigureAwait(false);
                    delay = _delayMin;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                AlarmsLog.NotifierStopped(logger, name, ex);
            }

            await Task.Delay(delay, time, ct).ConfigureAwait(false);
            delay = Next(delay);
        }
    }

    /// <summary>The messages are stored: only the acknowledgement is repeated while the log is away.</summary>
    private async Task AcknowledgeAsync(LogRecordBatch batch, CancellationToken ct)
    {
        for (var delay = _delayMin; ; delay = Next(delay))
        {
            try
            {
                await batch.AckAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (PipelineException)
            {
                await Task.Delay(delay, time, ct).ConfigureAwait(false);
            }
        }
    }

    private IEnumerable<Pending> Read(LogRecord record)
    {
        AlarmNotifications? asked;
        try
        {
            asked = record.BodyAs<AlarmTransitionBody>(registry).Notify is { } notify ? notify.Deserialize(AlarmJson.Info<AlarmNotifications>()) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            AlarmsLog.NotificationUnreadable(logger, record.Envelope.Id, ex);
            yield break;
        }

        // Without the part, the record asks for none; those of before this version were notified by the node that wrote them.
        if (asked is null || AlarmActionRunner.On(record.Envelope.Kind) is not { } on)
        {
            yield break;
        }

        foreach (var item in asked.Items)
        {
            var id = PartitionOperation.RecordId(record.Envelope.Id, asked.Alarm.Id.Value, item.Action ?? AlarmNotifications.StepIndex);
            yield return new Pending(item.Action, new AlarmNotification(id, asked.Alarm, item.Action is null ? "escalated" : "action", item.Groups, on, record.Envelope.Ts)
            {
                Parameters = item.Parameters,
                Policy = asked.Policy,
            });
        }
    }

    private async ValueTask StoreAsync(Line line, CancellationToken ct)
    {
        while (!line.Done)
        {
            var (action, notification) = line.Current;
            try
            {
                var outcome = await StoreAsync(notification, line.Refusals, ct).ConfigureAwait(false);
                if (outcome is not null)
                {
                    metrics.Action(AlarmActionKind.Notify, outcome);
                    if (action is not null || outcome != AlarmActionRunner.Succeeded)
                    {
                        _notes.Writer.TryWrite((notification.Alarm.Partition, notification.Id,
                            new AlarmNote(notification.Alarm.Id, action, notification.On, outcome, outcome == AlarmActionRunner.Failed ? AlarmErrors.ActionFailed : null)));
                    }
                }

                line.Stored();
            }
            catch (AlarmNotificationRefusedException ex)
            {
                line.Refusals++;
                AlarmsLog.NotificationRefused(logger, notification.Alarm.Id.Value, line.Refusals, ex);
                return;
            }
#pragma warning disable CA1031 // Nothing can be stored now, whatever the reason: the record waits.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                AlarmsLog.NotificationWaits(logger, notification.Alarm.Id.Value, ex);
                return;
            }
        }
    }

    /// <returns>The outcome, or <see langword="null"/> when the notification was handled before.</returns>
    private async Task<string?> StoreAsync(AlarmNotification notification, int refusals, CancellationToken ct)
    {
        if (refusals >= MaxRefusals)
        {
            try
            {
                return await hook.SkipAsync(notification, AlarmNotificationSkip.Impossible, ct).ConfigureAwait(false) ? AlarmActionRunner.Failed : null;
            }
            catch (AlarmNotificationRefusedException ex)
            {
                // The others must not wait for this one: it is given up without a trace in the database.
                AlarmsLog.NotificationRefused(logger, notification.Alarm.Id.Value, refusals + 1, ex);
                return AlarmActionRunner.Failed;
            }
        }

        // Hours late: a closed alarm needs nobody any more. One this node does not know may be open.
        var late = time.GetUtcNow() - notification.At > options.MaxAge;
        if (late && runtime.Find(notification.Alarm.Id) is { IsOpen: false })
        {
            return await hook.SkipAsync(notification, AlarmNotificationSkip.Outdated, ct).ConfigureAwait(false) ? Outdated : null;
        }

        return await hook.NotifyAsync(notification with { Late = late }, ct).ConfigureAwait(false) ? AlarmActionRunner.Succeeded : null;
    }

    /// <summary>Writes the lines on the timelines through the owners of the partitions, beside the reading: one that is away holds up no message.</summary>
    private Task WriteNotesAsync(CancellationToken stoppingToken) => Parallel.ForEachAsync(_notes.Reader.ReadAllAsync(stoppingToken),
        new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken }, async (item, ct) =>
        {
            var started = time.GetTimestamp();
            for (var delay = _delayMin; ; delay = Next(delay))
            {
                try
                {
                    await operations.InvokeAsync(item.Partition, AlarmNoteHandler.OperationName, item.Id,
                        JsonSerializer.SerializeToUtf8Bytes(item.Note, AlarmJson.Info<AlarmNote>()), ct).ConfigureAwait(false);
                    return;
                }
#pragma warning disable CA1031 // The messages are stored: only the line on the timeline is missing.
                catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    if (time.GetElapsedTime(started) > _noteFor)
                    {
                        AlarmsLog.NoteLost(logger, item.Note.Alarm.Value, item.Note.Outcome, ex);
                        return;
                    }
                }

                await Task.Delay(delay, time, ct).ConfigureAwait(false);
            }
        });

    private sealed record Pending(int? Action, AlarmNotification Notification);

    /// <summary>The notifications of one alarm that are not stored yet.</summary>
    private sealed class Line(IReadOnlyList<Pending> items)
    {
        private int _next;

        public int Priority { get; } = items.Min(i => i.Notification.Alarm.Priority);

        public int Refusals { get; set; }

        public bool Done => _next == items.Count;

        public Pending Current => items[_next];

        public void Stored()
        {
            _next++;
            Refusals = 0;
        }
    }
}

/// <summary>What became of a notification, for the timeline of its alarm.</summary>
/// <param name="Alarm">The alarm.</param>
/// <param name="Action">The index of the action; <see langword="null"/> for an escalation step.</param>
/// <param name="On">The transition.</param>
/// <param name="Outcome">The outcome.</param>
/// <param name="Error">The error, when it failed.</param>
internal sealed record AlarmNote(Watchpoint.Kernel.Ids.AlarmId Alarm, int? Action, AlarmActionOn On, string Outcome, string? Error);

/// <summary>Writes an <see cref="AlarmNote"/> as <c>alarm.actionExecuted</c> on the partition of the alarm.</summary>
/// <param name="runtime">The alarms.</param>
/// <param name="time">The clock.</param>
internal sealed class AlarmNoteHandler(AlarmRuntime runtime, TimeProvider time) : IPartitionOperationHandler
{
    /// <summary>The name of the operation.</summary>
    public const string OperationName = "alarms.notified";

    /// <inheritdoc />
    public string Name => OperationName;

    /// <inheritdoc />
    public IReadOnlyList<string> RepeatedKinds => ["alarm.*"];

    /// <inheritdoc />
    public PartitionOperationAnswer Run(PartitionContext context, PartitionOperation operation) => Run(new PartitionEmitter(context), operation);

    /// <summary>Writes the note.</summary>
    /// <param name="context">The emitter of the partition.</param>
    /// <param name="operation">The operation.</param>
    /// <returns>Nothing.</returns>
    internal PartitionOperationAnswer Run(IAlarmEmitter context, PartitionOperation operation)
    {
        var note = JsonSerializer.Deserialize(operation.Request.Span, AlarmJson.Info<AlarmNote>())!;

        // An alarm forgotten here is closed for long: a record would give it the state of the notification back.
        if (runtime.Partition(context.Partition).Find(note.Alarm) is { } alarm && !operation.IsRecorded(PartitionOperation.RecordId(operation.Id, alarm.Id.Value, 0)))
        {
            var detail = new Dictionary<string, object?> { ["on"] = AlarmMetrics.Camel(note.On.ToString()), ["kind"] = "notify", ["outcome"] = note.Outcome };
            if (note.Action is { } action)
            {
                detail["action"] = action;
            }

            if (note.Error is { } error)
            {
                detail["error"] = error;
            }

            runtime.Publish(context, [new AlarmTransition("alarm.actionExecuted", alarm, AlarmActor.System, time.GetUtcNow(), detail)], operation: operation.Id);
        }

        return new PartitionOperationAnswer(ReadOnlyMemory<byte>.Empty);
    }
}
