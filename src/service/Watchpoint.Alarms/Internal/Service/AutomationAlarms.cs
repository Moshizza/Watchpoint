using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>What the owner of the partition answers.</summary>
/// <param name="Alarm">The alarm: the new one, or the open one it was counted in; <see langword="null"/> without an error: that one is no longer open.</param>
/// <param name="Error">Why it was not raised.</param>
internal sealed record AutomationAlarmOutcome(AlarmId? Alarm, OperationError? Error);

/// <summary>Has the owner of the partition raise an alarm of an automation (spec ALM §7.4, PIP §8.3).</summary>
/// <param name="runtime">The alarms.</param>
/// <param name="operations">Runs operations on partitions.</param>
/// <param name="time">The clock.</param>
internal sealed class AutomationAlarms(AlarmRuntime runtime, IPartitionOperations operations, TimeProvider time) : IAutomationAlarms
{
    /// <inheritdoc />
    public async Task<Result<AlarmId>> RaiseAsync(AutomationAlarm alarm, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(alarm);

        // The id of the alarm is that of the operation as well: it is as unique as the step.
        using var shown = runtime.Shown.Expect([PartitionOperation.RecordId(alarm.Id.Value, alarm.Id.Value, 0)]);
        PartitionOperationResult result;
        try
        {
            result = await operations.InvokeAsync(
                AutomationAlarmHandler.PartitionOf(alarm), AutomationAlarmHandler.OperationName, alarm.Id.Value, JsonSerializer.SerializeToUtf8Bytes(alarm, AlarmJson.Info<AutomationAlarm>()), ct).ConfigureAwait(false);
        }
        catch (PipelineException ex) when (ex.Error.Code.Value is PipelineErrors.OperationNotConfirmedCode or PipelineErrors.OperationNotTakenCode or PipelineErrors.OperationNotYetCode)
        {
            return ex.Error;
        }

        var outcome = JsonSerializer.Deserialize(result.Body.Span, AlarmJson.Info<AutomationAlarmOutcome>())!;
        if (outcome is { Alarm: null, Error: null })
        {
            // The alarm to count it in is closed: a new one, at its own partition.
            return await RaiseAsync(alarm with { CountedIn = null, CountedInDevice = null }, ct).ConfigureAwait(false);
        }

        if (outcome.Error is { } error)
        {
            return error.ToError();
        }

        if (!result.Here && outcome.Alarm == alarm.Id && runtime.Find(alarm.Id) is null)
        {
            // The next step may ask this node about it.
            await shown.WaitAsync(_ => true, AlarmService.ShownWithin, time, ct).ConfigureAwait(false);
        }

        return outcome.Alarm!.Value;
    }
}

/// <summary>Raises the alarms of automations and scripts on the worker of their partition: that of the device, or of the rule for a system alarm.</summary>
/// <param name="runtime">The alarms.</param>
/// <param name="authorizer">The rights of the identities.</param>
/// <param name="time">The clock.</param>
/// <param name="systemLog">Where the records of system alarms go.</param>
/// <param name="ownership">The partitions of this node; every one without a cluster.</param>
/// <param name="system">Knows which system alarms this node has read.</param>
/// <param name="logger">The logger.</param>
internal sealed class AutomationAlarmHandler(AlarmRuntime runtime, IAlarmAuthorizer authorizer, TimeProvider time, ISystemAlarmLog? systemLog = null, IWorkOwnership? ownership = null,
    SystemAlarmProcessor? system = null, ILogger<AutomationAlarmHandler>? logger = null) : IPartitionOperationHandler
{
    /// <summary>The name of the operation.</summary>
    public const string OperationName = "alarms.raise";

    // On a single node it was answered when it ran, and is not asked for again: the stored state must have it.
    private readonly bool _clustered = ownership?.IsClustered == true;

    /// <inheritdoc />
    public string Name => OperationName;

    /// <inheritdoc />
    public bool AtOnce => true;

    /// <inheritdoc />
    public bool Knows(int partition) => runtime.Answered(partition).Since <= time.GetUtcNow() - PartitionOperation.Remembered;

    /// <summary>The partition an alarm belongs to.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <returns>The partition.</returns>
    public static int PartitionOf(AutomationAlarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        return (alarm.CountedIn is null ? alarm.Device : alarm.CountedInDevice) is { } device ? Partitioning.Of(device) : AlarmFunctions.SystemPartition(RuleOf(alarm).Id);
    }

    /// <inheritdoc />
    public PartitionOperationAnswer? Run(PartitionContext context, PartitionOperation operation) => Run(new PartitionEmitter(context), operation);

    /// <summary>Runs the operation.</summary>
    /// <param name="context">The emitter of the partition.</param>
    /// <param name="operation">The operation.</param>
    /// <returns>An <see cref="AutomationAlarmOutcome"/>; <see langword="null"/>: this node has not read the system alarms of the partition yet.</returns>
    internal PartitionOperationAnswer? Run(IAlarmEmitter context, PartitionOperation operation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(operation);
        var alarm = JsonSerializer.Deserialize(operation.Request.Span, AlarmJson.Info<AutomationAlarm>())!;
        var (rule, source, now) = (RuleOf(alarm), new AlarmSource(alarm.Device, alarm.Automation, alarm.Script?.Id), time.GetUtcNow());
        var lifecycle = runtime.Partition(context.Partition);
        var onDevice = (alarm.CountedIn is null ? alarm.Device : alarm.CountedInDevice) is not null;
        if (_clustered && !onDevice && system?.IsLive(context.Partition) == false)
        {
            // The worker runs before the system stream is read. Raised now, one that the last owner raised and somebody closed would come up again.
            return null;
        }

        if (_clustered && onDevice)
        {
            // Done here before this node lost the partition, and never written: a worker that runs holds no record back. It is done again.
            foreach (var unwritten in lifecycle.All.Where(a => a.Source.Automation == alarm.Automation && a.Source.Script == alarm.Script?.Id).Select(a => PartitionOperation.RecordId(operation.Id, a.Id.Value, 0)))
            {
                runtime.TakeBack(context.Partition, unwritten);
            }
        }

        if (lifecycle.Find(alarm.Id) is not null || operation.IsRecorded(PartitionOperation.RecordId(operation.Id, alarm.Id.Value, 0)))
        {
            return Answer(alarm.Id, WrittenAsync(onDevice, operation.Id, alarm.Id, isNew: false), alarm);
        }

        // What the open alarms do not tell: it was closed, or counted in one that was open already, perhaps by an earlier owner of the partition.
        if (runtime.Answered(context.Partition).Of(operation.Id) is { } before)
        {
            return Answer(before);
        }

        // The same from the log, when this node does not know it all (Knows).
        if (lifecycle.All.Select(a => a.Id).Concat(alarm.CountedIn is { } named ? [named] : [])
            .FirstOrDefault(a => operation.IsRecorded(PartitionOperation.RecordId(operation.Id, a.Value, 0))) is { Value: var logged } && logged != Guid.Empty)
        {
            return Answer(AlarmId.From(logged));
        }

        var wanted = new Alarm
        {
            Id = alarm.Id,
            RuleId = rule.Id,
            RuleVersion = rule.Version,
            RuleKey = rule.Key,
            Source = source,
            Partition = context.Partition,
            State = AlarmState.Active,
            Priority = alarm.Priority,
            InitialPriority = alarm.Priority,
            Title = Message.Of("alarms.title", ("name", alarm.Text)),
            RaisedAt = now,
            LastOccurrenceAt = now,
        };
        if (alarm.Identity is { } identity
            && new[] { alarm.Script is null ? null : AlarmPermissions.RaiseByScript, AlarmPermissions.View }.FirstOrDefault(p => p is not null && !authorizer.Decide(identity, p, wanted).Allowed) is { } missing)
        {
            // Nobody raises an alarm that they could not see themselves.
            return new PartitionOperationAnswer(Json(new AutomationAlarmOutcome(null, OperationError.From(Error.Forbidden(AlarmErrors.Forbidden, ("permission", missing))))));
        }

        // What a script does, its identity does; an automation acts as the service.
        var actor = alarm.Script is null ? AlarmActor.System with { Run = alarm.Run } : new AlarmActor(alarm.Identity, null, Identity.Contracts.ClientKind.Api) { Script = alarm.Script };
        if (alarm.CountedIn is { } last)
        {
            if (lifecycle.Occur(last, now) is not { } occurred)
            {
                return new PartitionOperationAnswer(Json(new AutomationAlarmOutcome(null, null)));
            }

            runtime.Publish(context, [occurred with { Actor = actor, Detail = new Dictionary<string, object?>(StringComparer.Ordinal) { ["text"] = alarm.Text } }],
                operation: operation.Id, repeated: _clustered);
            return Answer(last, WrittenAsync(onDevice, operation.Id, last, isNew: true), alarm);
        }

        var spec = new RaiseSpec(rule, TitleArgs: new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = alarm.Text });
        List<AlarmTransition> transitions = [.. lifecycle.Raise(spec, source, alarm.Priority, now, Guid.Empty, alarm.Id)];
        if (rule.Trigger is RuleTrigger.OnEvent { End: EndMode.Immediate })
        {
            transitions.AddRange(lifecycle.Resolve(rule.Id, source, now));
        }

        runtime.Publish(context, [.. transitions.Select(t => t with { Actor = actor, Detail = Detail(t.Detail, alarm) })], operation: operation.Id, repeated: _clustered);
        var id = transitions[0].Alarm.Id;
        return Answer(id, WrittenAsync(onDevice, operation.Id, id, isNew: true), alarm);
    }

    /// <summary>
    /// When the record of a system alarm is in the system stream; the worker of the partition does not write it. A new one is always asked for: the log can have
    /// refused it already, and then knows nothing of it. One of before can be of another node, which this log does not know either.
    /// </summary>
    private Task<bool>? WrittenAsync(bool onDevice, Guid operation, AlarmId alarm, bool isNew) =>
        !onDevice && PartitionOperation.RecordId(operation, alarm.Value, 0) is var record && (isNew || systemLog?.WroteHere(record) == true) ? systemLog?.WhenWrittenAsync(record) : null;

    private static AlarmRule RuleOf(AutomationAlarm alarm) => alarm.Script is not null ? AutomationRules.ByScript with { Key = alarm.ScriptRule ?? AutomationRules.ByScript.Key } : alarm.Identity is null ? AutomationRules.Failed : AutomationRules.Raised;

    private static Dictionary<string, object?> Detail(IReadOnlyDictionary<string, object?>? detail, AutomationAlarm alarm)
    {
        var all = detail is null ? new Dictionary<string, object?>(StringComparer.Ordinal) : new Dictionary<string, object?>(detail, StringComparer.Ordinal);
        if (alarm.Error is { } error)
        {
            all["error"] = error;
        }

        return all;
    }

    private PartitionOperationAnswer Answer(AlarmId id, Task<bool>? written = null, AutomationAlarm? raised = null) => new(Json(new AutomationAlarmOutcome(id, null)), written,
        raised is null || logger is null ? null : () => AlarmsLog.RaisedWithoutRecord(logger, id.Value, raised.Script is null ? "automation" : "script",
            raised.Script?.Id.Value ?? raised.Automation?.Value));

    private static byte[] Json(AutomationAlarmOutcome outcome) => JsonSerializer.SerializeToUtf8Bytes(outcome, AlarmJson.Info<AutomationAlarmOutcome>());
}
