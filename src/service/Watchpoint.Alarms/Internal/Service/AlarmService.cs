using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>Operator actions: each checks permission, then runs on the partition of the alarm and emits the records of its transitions (spec ALM §7.2, §7.3).</summary>
/// <param name="runtime">The alarms.</param>
/// <param name="partitions">Runs work on partition workers.</param>
/// <param name="permissions">The permissions.</param>
/// <param name="time">The clock.</param>
internal sealed class AlarmService(AlarmRuntime runtime, IAlarmPartitions partitions, IAlarmPermissions permissions, TimeProvider time) : IAlarmService
{
    /// <summary>The largest batch.</summary>
    public const int MaxBatch = 500;

    /// <inheritdoc />
    public Task<Result> AcknowledgeAsync(AlarmId id, AlarmActor actor, CancellationToken ct) =>
        RunAsync(id, actor, AlarmPermissionNames.Acknowledge, (l, a, _, now) => l.Acknowledge(id, actor, now), ct);

    /// <inheritdoc />
    public async Task<Result<BatchResult>> AcknowledgeManyAsync(IReadOnlyList<AlarmId> ids, AlarmActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count > MaxBatch)
        {
            return Error.Validation(AlarmErrors.BatchTooLarge, [new FieldError("/ids", ErrorCode.FromTrusted(AlarmErrors.BatchTooLarge), new Dictionary<string, object?> { ["max"] = MaxBatch })]);
        }

        var items = new List<BatchItemResult>(ids.Count);
        foreach (var id in ids)
        {
            var result = await AcknowledgeAsync(id, actor, ct).ConfigureAwait(false);
            items.Add(new BatchItemResult(id, result.IsSuccess ? null : result.Error));
        }

        return new BatchResult(items);
    }

    /// <inheritdoc />
    public Task<Result> CommentAsync(AlarmId id, AlarmActor actor, string text, IReadOnlyList<FileId>? attachments, CancellationToken ct) =>
        RunAsync(id, actor, AlarmPermissionNames.Comment, (l, _, _, now) => l.Comment(id, actor, text, attachments, now), ct);

    /// <inheritdoc />
    public Task<Result> TransferAsync(AlarmId id, AlarmActor actor, AlarmOwner newOwner, string? message, CancellationToken ct) =>
        RunAsync(id, actor, AlarmPermissionNames.Transfer, (l, _, _, now) => l.Transfer(id, actor, newOwner, message, now), ct);

    /// <inheritdoc />
    public Task<Result> TakeOwnershipAsync(AlarmId id, AlarmActor actor, CancellationToken ct) =>
        RunAsync(id, actor, AlarmPermissionNames.Transfer, (l, _, _, now) => l.TakeOwnership(id, actor, now), ct);

    /// <inheritdoc />
    public Task<Result> ShelveAsync(AlarmId id, AlarmActor actor, TimeSpan duration, string reason, CancellationToken ct) =>
        RunAsync(id, actor, AlarmPermissionNames.Shelve, (l, a, _, now) => l.Shelve(id, actor, duration, reason, now, permissions.MaxShelve(actor, a)), ct);

    /// <inheritdoc />
    public Task<Result> UnshelveAsync(AlarmId id, AlarmActor actor, CancellationToken ct) =>
        RunAsync(id, actor, AlarmPermissionNames.Shelve, (l, _, _, now) => l.Unshelve(id, actor, now), ct);

    /// <inheritdoc />
    public Task<Result> CloseAsync(AlarmId id, AlarmActor actor, string? report, CancellationToken ct) =>
        RunAsync(id, actor, AlarmPermissionNames.Close, (l, a, _, now) => l.Close(id, actor, report, now, permissions.MayCloseWithoutReport(actor, a)), ct);

    /// <inheritdoc />
    public Task<Result> AnswerProcedureStepAsync(AlarmId id, AlarmActor actor, string stepId, ProcedureAnswer answer, CancellationToken ct) =>
        RunAsync(id, actor, AlarmPermissionNames.Comment, (l, _, _, now) => l.AnswerProcedureStep(id, actor, stepId, answer, now), ct);

    private async Task<Result> RunAsync(
        AlarmId id,
        AlarmActor actor,
        string permission,
        Func<AlarmLifecycle, Alarm, IAlarmEmitter, DateTimeOffset, Result<IReadOnlyList<AlarmTransition>>> action,
        CancellationToken ct)
    {
        if (runtime.Find(id) is not { } alarm)
        {
            return Error.NotFound(AlarmErrors.NotFound, ("id", id.ToString()));
        }

        if (!permissions.Allows(actor, permission, alarm))
        {
            return Error.Forbidden(AlarmErrors.Forbidden, ("permission", permission));
        }

        return await partitions.RunAsync(alarm.Partition, context =>
        {
            var lifecycle = runtime.Partition(alarm.Partition);
            var current = lifecycle.Find(id) ?? alarm;
            var result = action(lifecycle, current, context, time.GetUtcNow());
            if (!result.TryGetValue(out var transitions, out var error))
            {
                return Result.Failure(error!);
            }

            runtime.Publish(context, transitions);
            return Result.Success();
        }, ct).ConfigureAwait(false);
    }
}
