using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.History.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>
/// Evaluates the system-scope rules (no device) on the records of the system stream (<c>WP_SYS</c>) and hands the requests to the partition of each rule
/// (spec ALM §5). After a restart the records since the last snapshot are replayed first, with the rules of ALM §9.
/// </summary>
/// <param name="rules">The rules in force.</param>
/// <param name="evaluators">The evaluators of the partitions (they hold the applied sequence of <c>WP_SYS</c>).</param>
/// <param name="runtime">The alarms.</param>
/// <param name="partitions">Runs work on partition workers.</param>
internal sealed class SystemAlarmProcessor(RuleSet rules, AlarmEvaluators evaluators, AlarmRuntime runtime, IAlarmPartitions partitions)
{
    // Between the start and CompleteReplayAsync, one caller.
    private readonly Dictionary<int, ReplayedRequests> _replayed = [];

    /// <summary>The replay set alarms without a transition: the open live lists do not know them yet.</summary>
    private volatile bool _restored;

    /// <summary>Gets the partitions of the system-scope rules, disabled ones included: their sequence follows the stream too.</summary>
    private IReadOnlyList<int> Targets => [.. rules.Index.Rules.Where(r => r.Rule.Scope.System).Select(r => AlarmFunctions.SystemPartition(r.Rule.Id)).Distinct()];

    /// <summary>Gets a value indicating whether the rules are loaded: a system event read before would be lost for them.</summary>
    public bool Ready => rules.Loaded;

    /// <summary>Gets the first sequence to replay: after the oldest one applied by a partition with system rules.</summary>
    /// <param name="ct">Cancels waiting (for the partition workers to run).</param>
    /// <returns>The sequence, or <see langword="null"/> without system rules.</returns>
    public async Task<long?> ReplayFromAsync(CancellationToken ct)
    {
        long? first = null;
        foreach (var partition in Targets)
        {
            var applied = await partitions.RunAsync(partition, _ => evaluators.For(partition).SystemSequence, ct).ConfigureAwait(false);
            first = Math.Min(first ?? long.MaxValue, applied + 1);
        }

        return first;
    }

    /// <summary>Processes a system event.</summary>
    /// <param name="record">The <c>sysevent</c> record.</param>
    /// <param name="replay">Whether the record is replayed at start: its requests wait for the alarm records that follow.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public async Task ProcessAsync(LogRecord record, bool replay, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var body = record.BodyAs<SysEventBody>(runtime.Registry);
        var at = record.Envelope.Src ?? record.Envelope.Ts;
        var kind = "sysevent:" + body.Kind;
        var payload = new PayloadObject(kind, (body.Severity ?? Watchpoint.Model.Contracts.Severity.Normal).ToString(), at, body.Payload);
        foreach (var partition in Targets)
        {
            await partitions.RunAsync(partition, emitter =>
            {
                var evaluator = evaluators.For(partition);
                if (record.Sequence <= evaluator.SystemSequence)
                {
                    return 0;
                }

                evaluator.SystemSequence = record.Sequence;
                var requests = evaluator.Process(new AlarmInput.EventInput(kind, null, payload, at, replay));
                if (replay)
                {
                    Replayed(partition).Add(requests);
                }
                else if (requests.Count > 0)
                {
                    runtime.Handle(emitter, requests);
                }

                return 0;
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Applies an alarm record of the system stream written by an earlier run.</summary>
    /// <param name="record">The record.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public Task ReplayAsync(LogRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var body = record.BodyAs<AlarmTransitionBody>(runtime.Registry);
        var rule = Kernel.Ids.AlarmRuleId.From(body.RuleId);
        var partition = AlarmFunctions.SystemPartition(rule);
        return partitions.RunAsync(partition, _ =>
        {
            var evaluator = evaluators.For(partition);
            if (record.Sequence > evaluator.SystemSequence)
            {
                evaluator.SystemSequence = record.Sequence;
                runtime.Replay(partition, record);
                _restored = true;
                evaluator.Recorded(record.Envelope.Kind, rule, null, record.Envelope.Ts);
                Replayed(partition).Recorded(record.Envelope.Kind, rule, null, record.Envelope.Ts);
            }

            return 0;
        }, ct);
    }

    /// <summary>
    /// Ends the replay: applies the requests no alarm record was found for. The event came while the node was down or starting, or the node
    /// stopped before it wrote the record: it was not handled before, so its actions run.
    /// </summary>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public async Task CompleteReplayAsync(CancellationToken ct)
    {
        foreach (var (partition, replayed) in _replayed.ToList())
        {
            await partitions.RunAsync(partition, emitter =>
            {
                if (replayed.Take() is { Count: > 0 } left)
                {
                    runtime.Handle(emitter, [.. left.Select(r => r with { Replay = false })]);
                }

                return 0;
            }, ct).ConfigureAwait(false);
            _replayed.Remove(partition);
        }

        if (_restored)
        {
            _restored = false;
            runtime.OnRecovered();
        }
    }

    private ReplayedRequests Replayed(int partition) => _replayed.TryGetValue(partition, out var requests) ? requests : _replayed[partition] = new ReplayedRequests();
}

/// <summary>
/// Reads the system stream (<c>WP_SYS</c>). At start it replays what follows the last snapshot (system events and the alarm records they caused); then
/// a durable consumer feeds the system events to the rules, and skips what was replayed.
/// </summary>
internal sealed class SystemAlarmWorker(
    ILogConsumerFactory consumers, IEventLogReader reader, ILogRecordTypeRegistry registry, SystemAlarmProcessor processor, ISystemAlarmLog log, ILogger<SystemAlarmWorker> logger)
    : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (await RetriedAsync(ReplayAsync, stoppingToken).ConfigureAwait(false))
        {
            await RetriedAsync(FollowAsync, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Replays the stream after the last snapshot. A second attempt goes on where the first one failed.</summary>
    private async Task ReplayAsync(CancellationToken ct)
    {
        while (!processor.Ready)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
        }

        if (await processor.ReplayFromAsync(ct).ConfigureAwait(false) is not { } from)
        {
            return;
        }

        await foreach (var record in reader.ReadGlobalAsync(LogStream.Sys, from, ct).ConfigureAwait(false))
        {
            if (!registry.CanRead(record))
            {
                continue;
            }

            if (record.Envelope.Kind == HistoryRecordKinds.SysEvent)
            {
                await processor.ProcessAsync(record, replay: true, ct).ConfigureAwait(false);
            }
            else if (record.Envelope.Kind.StartsWith("alarm.", StringComparison.Ordinal) && record.Envelope.Kind != HistoryRecordKinds.AlarmNotificationStatus
                && !log.WroteHere(record.Envelope.Id))
            {
                await processor.ReplayAsync(record, ct).ConfigureAwait(false);
            }
        }

        await processor.CompleteReplayAsync(ct).ConfigureAwait(false);
    }

    private async Task FollowAsync(CancellationToken ct)
    {
        await using var consumer = consumers.CreateDurable("alarms-sys", LogStream.Sys, [HistoryRecordKinds.SysEvent], new LogConsumerOptions(100, TimeSpan.FromSeconds(1)));
        await foreach (var batch in consumer.ReadBatchesAsync(ct).ConfigureAwait(false))
        {
            foreach (var record in batch.Records.Where(registry.CanRead))
            {
                await processor.ProcessAsync(record, replay: false, ct).ConfigureAwait(false);
            }

            await batch.AckAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Runs work until it ends by itself; a stream or pipeline that is not available is tried again.</summary>
    /// <returns><see langword="false"/> when the node stops.</returns>
    private async Task<bool> RetriedAsync(Func<CancellationToken, Task> work, CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await work(stoppingToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (ex is PipelineException or InvalidOperationException)
            {
                AlarmsLog.SystemStreamStopped(logger, ex);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
        }
    }
}
