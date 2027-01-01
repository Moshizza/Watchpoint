using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>What a person does to an alarm.</summary>
internal enum AlarmActionVerb
{
    /// <summary>Acknowledge.</summary>
    Acknowledge,

    /// <summary>Comment.</summary>
    Comment,

    /// <summary>Transfer.</summary>
    Transfer,

    /// <summary>Take ownership.</summary>
    Take,

    /// <summary>Shelve.</summary>
    Shelve,

    /// <summary>End the shelving.</summary>
    Unshelve,

    /// <summary>Close.</summary>
    Close,

    /// <summary>Answer a step of the procedure.</summary>
    AnswerStep,

    /// <summary>Acknowledge when nobody has, and close.</summary>
    Finish,

    /// <summary>Change the priority.</summary>
    SetPriority,
}

/// <summary>
/// An action on alarms of one partition, on its way to the node that runs the partition. The limits in here are those of the rights where the
/// actor is signed in; that node asks for the rights again, and the stricter answer counts.
/// </summary>
/// <param name="Kind">The action.</param>
/// <param name="Alarms">The alarms.</param>
/// <param name="Actor">Who does it.</param>
internal sealed record AlarmAction(AlarmActionVerb Kind, IReadOnlyList<AlarmId> Alarms, AlarmActor Actor)
{
    /// <summary>Gets the comment, the message, the reason or the report.</summary>
    public string? Text { get; init; }

    /// <summary>Gets the files attached to a comment.</summary>
    public IReadOnlyList<FileId>? Attachments { get; init; }

    /// <summary>Gets the new owner.</summary>
    public AlarmOwner? Owner { get; init; }

    /// <summary>Gets for how long to shelve.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Gets the longest the actor may shelve.</summary>
    public TimeSpan? MaxShelve { get; init; }

    /// <summary>Gets a value indicating whether the actor may close without the report the rule requires.</summary>
    public bool MayCloseWithoutReport { get; init; }

    /// <summary>Gets the new priority.</summary>
    public int? Priority { get; init; }

    /// <summary>Gets the step of the procedure.</summary>
    public string? Step { get; init; }

    /// <summary>Gets its answer.</summary>
    public ProcedureAnswer? Answer { get; init; }
}

/// <summary>The outcome of an action: one entry per alarm, <see langword="null"/> when it was done.</summary>
/// <param name="Errors">The entries, in the order of the request.</param>
internal sealed record AlarmActionOutcome(IReadOnlyList<OperationError?> Errors);

/// <summary>Runs the actions of people on the worker of the alarms' partition (spec ALM §7.3, PIP §8.3): it checks the rights as they are now, then the state.</summary>
/// <param name="runtime">The alarms.</param>
/// <param name="rights">The rights of the actor.</param>
/// <param name="time">The clock.</param>
/// <param name="systemLog">Where the records of system alarms go.</param>
internal sealed class AlarmActionHandler(AlarmRuntime runtime, AlarmActionRights rights, TimeProvider time, ISystemAlarmLog? systemLog = null) : IPartitionOperationHandler
{
    /// <summary>The name of the operation.</summary>
    public const string OperationName = "alarms.action";

    /// <inheritdoc />
    public string Name => OperationName;

    /// <inheritdoc />
    public IReadOnlyList<string> RepeatedKinds => ["alarm.*"];

    /// <inheritdoc />
    public PartitionOperationAnswer Run(PartitionContext context, PartitionOperation operation) => Run(new PartitionEmitter(context), operation);

    /// <summary>Runs an action.</summary>
    /// <param name="context">The emitter of the partition.</param>
    /// <param name="operation">The operation.</param>
    /// <returns>An <see cref="AlarmActionOutcome"/>.</returns>
    internal PartitionOperationAnswer Run(IAlarmEmitter context, PartitionOperation operation)
    {
        var action = JsonSerializer.Deserialize(operation.Request.Span, AlarmJson.Info<AlarmAction>())!;
        var lifecycle = runtime.Partition(context.Partition);
        var errors = new List<OperationError?>(action.Alarms.Count);
        var written = new List<Task<bool>>();
        var emitted = new List<Guid>();
        foreach (var id in action.Alarms)
        {
            var record = PartitionOperation.RecordId(operation.Id, id.Value, 0);
            if (operation.IsRecorded(record))
            {
                errors.Add(null);
                continue;
            }

            if (!Allowed(action, id).TryGetValue(out var allowed, out var error)
                || !Apply(lifecycle, allowed, id, time.GetUtcNow()).TryGetValue(out var transitions, out error))
            {
                errors.Add(OperationError.From(error));
                continue;
            }

            runtime.Publish(context, transitions, operation: operation.Id);
            errors.Add(null);
            if (systemLog is not null && transitions.Count > 0 && transitions[0].Alarm.Source.Device is null)
            {
                written.Add(systemLog.WhenWrittenAsync(record));
            }
            else
            {
                emitted.AddRange(transitions.Select((_, i) => PartitionOperation.RecordId(operation.Id, id.Value, i)));
            }
        }

        return new PartitionOperationAnswer(
            JsonSerializer.SerializeToUtf8Bytes(new AlarmActionOutcome(errors), AlarmJson.Info<AlarmActionOutcome>()),
            written.Count == 0 ? null : AllAsync(written),
            () => emitted.ForEach(record => runtime.TakeBack(context.Partition, record)));
    }

    /// <summary>The action within the rights of now; an alarm that is gone is left to the lifecycle to refuse.</summary>
    private Result<AlarmAction> Allowed(AlarmAction action, AlarmId id)
    {
        if (runtime.Find(id) is not { } alarm)
        {
            return action;
        }

        if (!rights.Check(action, alarm).TryGetValue(out var now, out var error))
        {
            return error;
        }

        return now with
        {
            MaxShelve = Shorter(action.MaxShelve, now.MaxShelve),
            MayCloseWithoutReport = action.MayCloseWithoutReport && now.MayCloseWithoutReport,
        };
    }

    private static TimeSpan? Shorter(TimeSpan? a, TimeSpan? b) => a is null || b < a ? b : a;

    private static Result<IReadOnlyList<AlarmTransition>> Apply(AlarmLifecycle alarms, AlarmAction action, AlarmId id, DateTimeOffset now) => action.Kind switch
    {
        AlarmActionVerb.Acknowledge => alarms.Acknowledge(id, action.Actor, now),
        AlarmActionVerb.Comment => alarms.Comment(id, action.Actor, action.Text!, action.Attachments, now),
        AlarmActionVerb.Transfer => alarms.Transfer(id, action.Actor, action.Owner!, action.Text, now),
        AlarmActionVerb.Take => alarms.TakeOwnership(id, action.Actor, now),
        AlarmActionVerb.Shelve => alarms.Shelve(id, action.Actor, action.Duration ?? TimeSpan.Zero, action.Text!, now, action.MaxShelve),
        AlarmActionVerb.Unshelve => alarms.Unshelve(id, action.Actor, now),
        AlarmActionVerb.Close => alarms.Close(id, action.Actor, action.Text, now, action.MayCloseWithoutReport),
        AlarmActionVerb.AnswerStep => alarms.AnswerProcedureStep(id, action.Actor, action.Step!, action.Answer!, now),
        AlarmActionVerb.Finish => alarms.Finish(id, action.Actor, action.Text, now, action.MayCloseWithoutReport),
        AlarmActionVerb.SetPriority => alarms.SetPriority(id, action.Actor, action.Priority!.Value, now),
        _ => throw new InvalidOperationException($"Unknown alarm action {action.Kind}."),
    };

    private static async Task<bool> AllAsync(List<Task<bool>> written) => (await Task.WhenAll(written).ConfigureAwait(false)).All(w => w);
}
