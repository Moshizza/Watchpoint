using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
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
        catch (PipelineException ex) when (ex.Error.Code.Value is PipelineErrors.OperationNotConfirmedCode or PipelineErrors.OperationNotTakenCode)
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
internal sealed class AutomationAlarmHandler(AlarmRuntime runtime, IAlarmAuthorizer authorizer, TimeProvider time, ISystemAlarmLog? systemLog = null) : IPartitionOperationHandler
{
    /// <summary>The name of the operation.</summary>
    public const string OperationName = "alarms.raise";

    /// <inheritdoc />
    public string Name => OperationName;

    /// <inheritdoc />
    public bool AtOnce => true;

    /// <summary>The partition an alarm belongs to.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <returns>The partition.</returns>
    public static int PartitionOf(AutomationAlarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        return (alarm.CountedIn is null ? alarm.Device : alarm.CountedInDevice) is { } device ? Partitioning.Of(device) : AlarmFunctions.SystemPartition(RuleOf(alarm).Id);
    }

    /// <inheritdoc />
    public PartitionOperationAnswer Run(PartitionContext context, PartitionOperation operation) => Run(new PartitionEmitter(context), operation);

    /// <summary>Runs the operation.</summary>
    /// <param name="context">The emitter of the partition.</param>
    /// <param name="operation">The operation.</param>
    /// <returns>An <see cref="AutomationAlarmOutcome"/>.</returns>
    internal PartitionOperationAnswer Run(IAlarmEmitter context, PartitionOperation operation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(operation);
        var alarm = JsonSerializer.Deserialize(operation.Request.Span, AlarmJson.Info<AutomationAlarm>())!;
        var (rule, source, now) = (RuleOf(alarm), new AlarmSource(alarm.Device, alarm.Automation, alarm.Script?.Id), time.GetUtcNow());
        var lifecycle = runtime.Partition(context.Partition);
        if (lifecycle.Find(alarm.Id) is not null)
        {
            return Answer(alarm.Id);
        }

        // One that was open already when an earlier owner of the partition counted this failure in it.
        if (lifecycle.All.FirstOrDefault(a => a.Source.Automation == alarm.Automation && a.Source.Script == alarm.Script?.Id && operation.IsRecorded(PartitionOperation.RecordId(operation.Id, a.Id.Value, 0))) is { } counted)
        {
            return Answer(counted.Id);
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
        var actor = alarm.Script is null ? AlarmActor.System with { Run = alarm.Run, Cause = alarm.Cause } : new AlarmActor(alarm.Identity, null, Identity.Contracts.ClientKind.Api) { Script = alarm.Script };
        if (alarm.CountedIn is { } last)
        {
            if (lifecycle.Occur(last, now) is not { } occurred)
            {
                return new PartitionOperationAnswer(Json(new AutomationAlarmOutcome(null, null)));
            }

            runtime.Publish(context, [occurred with { Actor = actor, Detail = new Dictionary<string, object?>(StringComparer.Ordinal) { ["text"] = alarm.Text } }],
                operation: operation.Id);
            return Answer(last, alarm.CountedInDevice is null ? systemLog?.WhenWrittenAsync(PartitionOperation.RecordId(operation.Id, last.Value, 0)) : null);
        }

        var spec = new RaiseSpec(rule, TitleArgs: new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = alarm.Text });
        List<AlarmTransition> transitions = [.. lifecycle.Raise(spec, source, alarm.Priority, now, Guid.Empty, alarm.Id)];
        if (rule.Trigger is RuleTrigger.OnEvent { End: EndMode.Immediate })
        {
            transitions.AddRange(lifecycle.Resolve(rule.Id, source, now));
        }

        runtime.Publish(context, [.. transitions.Select(t => t with { Actor = actor, Detail = Detail(t.Detail, alarm) })], operation: operation.Id);
        var id = transitions[0].Alarm.Id;
        return Answer(id, alarm.Device is null ? systemLog?.WhenWrittenAsync(PartitionOperation.RecordId(operation.Id, id.Value, 0)) : null);
    }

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

    private static PartitionOperationAnswer Answer(AlarmId id, Task<bool>? written = null) => new(Json(new AutomationAlarmOutcome(id, null)), written);

    private static byte[] Json(AutomationAlarmOutcome outcome) => JsonSerializer.SerializeToUtf8Bytes(outcome, AlarmJson.Info<AutomationAlarmOutcome>());
}
