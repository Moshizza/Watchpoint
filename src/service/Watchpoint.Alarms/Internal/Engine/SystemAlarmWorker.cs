using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.History.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>Evaluates the system-scope rules (no device) on one system event and hands the requests to the partition of each rule (spec ALM §5).</summary>
/// <param name="rules">The rules in force.</param>
/// <param name="evaluators">The evaluators of the partitions.</param>
/// <param name="runtime">The alarms.</param>
/// <param name="partitions">Runs work on partition workers.</param>
internal sealed class SystemAlarmProcessor(RuleSet rules, AlarmEvaluators evaluators, AlarmRuntime runtime, IAlarmPartitions partitions)
{
    /// <summary>Processes a system event.</summary>
    /// <param name="body">The <c>sysevent</c> record body.</param>
    /// <param name="at">The time of the event.</param>
    /// <param name="replayed">Whether the record is a replay.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public async Task ProcessAsync(SysEventBody body, DateTimeOffset at, bool replayed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        var targets = rules.Index.Rules.Where(r => r.Rule.Scope.System && r.Rule.Enabled).Select(r => AlarmFunctions.SystemPartition(r.Rule.Id)).Distinct().ToList();
        if (targets.Count == 0)
        {
            return;
        }

        var kind = "sysevent:" + body.Kind;
        var payload = new PayloadObject(kind, (body.Severity ?? Watchpoint.Model.Contracts.Severity.Normal).ToString(), at, body.Payload);
        foreach (var partition in targets)
        {
            await partitions.RunAsync(partition, emitter =>
            {
                var requests = evaluators.For(partition).Process(new AlarmInput.EventInput(kind, null, payload, at, replayed));
                if (requests.Count > 0)
                {
                    runtime.Handle(emitter, requests);
                }

                return 0;
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Applies an alarm record of the system stream written by an earlier run (recovery).</summary>
    /// <param name="record">The record.</param>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task.</returns>
    public Task ReplayAsync(LogRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var body = record.BodyAs<AlarmTransitionBody>(runtime.Registry);
        var partition = AlarmFunctions.SystemPartition(Kernel.Ids.AlarmRuleId.From(body.RuleId));
        return partitions.RunAsync(partition, _ =>
        {
            runtime.Replay(partition, record);
            return 0;
        }, ct);
    }
}

/// <summary>Reads the system stream (<c>WP_SYS</c>): system events feed the system-scope rules; alarm records of an earlier run restore system alarms.</summary>
internal sealed class SystemAlarmWorker(
    ILogConsumerFactory consumers, ILogRecordTypeRegistry registry, SystemAlarmProcessor processor, ISystemAlarmLog log, ILogger<SystemAlarmWorker> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Loop("alarms-sys", HistoryRecordKinds.SysEvent, ApplyEventAsync, stoppingToken), Loop("alarms-sys-state", HistoryRecordKinds.AlarmFilter, ApplyAlarmAsync, stoppingToken));

    private Task ApplyEventAsync(LogRecord record, CancellationToken ct) =>
        processor.ProcessAsync(record.BodyAs<SysEventBody>(registry), record.Envelope.Src ?? record.Envelope.Ts, replayed: false, ct);

    private Task ApplyAlarmAsync(LogRecord record, CancellationToken ct) => log.WroteHere(record.Envelope.Id) ? Task.CompletedTask : processor.ReplayAsync(record, ct);

    private async Task Loop(string name, string kind, Func<LogRecord, CancellationToken, Task> apply, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var consumer = consumers.CreateDurable(name, LogStream.Sys, [kind], new LogConsumerOptions(100, TimeSpan.FromSeconds(1)));
                await foreach (var batch in consumer.ReadBatchesAsync(stoppingToken).ConfigureAwait(false))
                {
                    foreach (var record in batch.Records.Where(registry.CanRead))
                    {
                        await apply(record, stoppingToken).ConfigureAwait(false);
                    }

                    await batch.AckAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is PipelineException or InvalidOperationException)
            {
                AlarmsLog.SystemStreamStopped(logger, ex);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
        }
    }
}
