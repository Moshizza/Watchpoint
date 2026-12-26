using System.Security.Cryptography;
using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>
/// Operator actions (spec ALM §7.2, §7.3): each checks the rights here, then runs as an operation on the partition of the alarm, whichever
/// node runs it (<see cref="AlarmActionHandler"/>), and answers when this node shows it too.
/// </summary>
/// <param name="runtime">The alarms.</param>
/// <param name="operations">Runs operations on partitions.</param>
/// <param name="rights">The rights of the actor.</param>
/// <param name="time">The clock.</param>
/// <param name="files">The files of comments; <see langword="null"/> without the files module.</param>
/// <param name="references">The entities that use them.</param>
internal sealed class AlarmService(AlarmRuntime runtime, IPartitionOperations operations, AlarmActionRights rights, TimeProvider time,
    IFileStore? files = null, IFileReferences? references = null) : IAlarmService
{
    /// <summary>The largest batch.</summary>
    public const int MaxBatch = 500;

    /// <summary>How long an answer waits until this node has read what another node wrote.</summary>
    internal static readonly TimeSpan ShownWithin = TimeSpan.FromSeconds(2);

    private readonly AlarmAttachmentCheck _attachments = new(files, references, time);

    /// <inheritdoc />
    public Task<Result> AcknowledgeAsync(AlarmId id, AlarmActor actor, CancellationToken ct) =>
        ActAsync(new AlarmAction(AlarmActionVerb.Acknowledge, [id], actor), ct);

    /// <inheritdoc />
    public async Task<Result<BatchResult>> AcknowledgeManyAsync(IReadOnlyList<AlarmId> ids, AlarmActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(actor);
        if (ids.Count > MaxBatch)
        {
            return Error.Validation(AlarmErrors.BatchTooLarge, [new FieldError("/ids", ErrorCode.FromTrusted(AlarmErrors.BatchTooLarge), new Dictionary<string, object?> { ["max"] = MaxBatch })]);
        }

        var errors = new Error?[ids.Count];
        var allowed = new List<(int Index, int Partition)>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            if (Check(new AlarmAction(AlarmActionVerb.Acknowledge, [ids[i]], actor)).TryGetValue(out var found, out var error))
            {
                allowed.Add((i, found.Partition));
            }
            else
            {
                errors[i] = error;
            }
        }

        // One operation per partition: a partition whose node does not answer fails alone.
        await Task.WhenAll(allowed.GroupBy(a => a.Partition, a => a.Index).Select(async group =>
        {
            int[] indexes = [.. group];
            var outcome = await SendAsync(group.Key, new AlarmAction(AlarmActionVerb.Acknowledge, [.. indexes.Select(i => ids[i])], actor), ct).ConfigureAwait(false);
            for (var i = 0; i < indexes.Length; i++)
            {
                errors[indexes[i]] = outcome[i];
            }
        })).ConfigureAwait(false);
        return new BatchResult([.. ids.Select((id, i) => new BatchItemResult(id, errors[i]))]);
    }

    /// <inheritdoc />
    public async Task<Result> CommentAsync(AlarmId id, AlarmActor actor, string text, IReadOnlyList<FileId>? attachments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var action = new AlarmAction(AlarmActionVerb.Comment, [id], actor) { Text = text, Attachments = attachments };

        // The rights come first: who may not comment learns nothing about files.
        if (attachments is { Count: > 0 })
        {
            if (!Check(action).TryGetValue(out _, out var error))
            {
                return error;
            }

            if (await _attachments.RefuseAsync(id, actor.User, attachments, ct).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }
        }

        return await ActAsync(action, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Result> TransferAsync(AlarmId id, AlarmActor actor, AlarmOwner newOwner, string? message, CancellationToken ct) =>
        ActAsync(new AlarmAction(AlarmActionVerb.Transfer, [id], actor) { Owner = newOwner, Text = message }, ct);

    /// <inheritdoc />
    public Task<Result> TakeOwnershipAsync(AlarmId id, AlarmActor actor, CancellationToken ct) =>
        ActAsync(new AlarmAction(AlarmActionVerb.Take, [id], actor), ct);

    /// <inheritdoc />
    public Task<Result> ShelveAsync(AlarmId id, AlarmActor actor, TimeSpan duration, string reason, CancellationToken ct) =>
        ActAsync(new AlarmAction(AlarmActionVerb.Shelve, [id], actor) { Duration = duration, Text = reason }, ct);

    /// <inheritdoc />
    public Task<Result> UnshelveAsync(AlarmId id, AlarmActor actor, CancellationToken ct) =>
        ActAsync(new AlarmAction(AlarmActionVerb.Unshelve, [id], actor), ct);

    /// <inheritdoc />
    public Task<Result> CloseAsync(AlarmId id, AlarmActor actor, string? report, CancellationToken ct) =>
        ActAsync(new AlarmAction(AlarmActionVerb.Close, [id], actor) { Text = report }, ct);

    /// <inheritdoc />
    public async Task<Result> AnswerProcedureStepAsync(AlarmId id, AlarmActor actor, string stepId, ProcedureAnswer answer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(answer);
        var action = new AlarmAction(AlarmActionVerb.AnswerStep, [id], actor) { Step = stepId, Answer = answer };

        // A photo is a file of the alarm, as those of a comment.
        if (runtime.Find(id) is { } alarm && runtime.Partition(alarm.Partition).ProcedureOf(alarm)?.Steps.FirstOrDefault(s => s.Id == stepId) is { } step
            && Procedures.ProcedureRules.PhotoOf(step, answer.Value) is { } photo)
        {
            if (!Check(action).TryGetValue(out _, out var error))
            {
                return error;
            }

            if (!await _attachments.AcceptsAsync(id, actor.User, photo, ct).ConfigureAwait(false))
            {
                return Error.Validation(AlarmErrors.AttachmentInvalid, [new FieldError("/value", ErrorCode.FromTrusted(AlarmErrors.AttachmentInvalid), new Dictionary<string, object?>())]);
            }
        }

        return await ActAsync(action, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Result> FinishAsync(AlarmId id, AlarmActor actor, string? report, CancellationToken ct) =>
        ActAsync(new AlarmAction(AlarmActionVerb.Finish, [id], actor) { Text = report }, ct);

    /// <inheritdoc />
    public Task<Result> SetPriorityAsync(AlarmId id, AlarmActor actor, int priority, CancellationToken ct) =>
        ActAsync(new AlarmAction(AlarmActionVerb.SetPriority, [id], actor) { Priority = priority }, ct);

    /// <summary>The alarm's partition and the action within the limits of the actor's rights.</summary>
    private Result<(int Partition, AlarmAction Action)> Check(AlarmAction action)
    {
        if (runtime.Find(action.Alarms[0]) is not { } alarm)
        {
            return Error.NotFound(AlarmErrors.NotFound, ("id", action.Alarms[0].ToString()));
        }

        return rights.Check(action, alarm).TryGetValue(out var allowed, out var error) ? (alarm.Partition, allowed) : error;
    }

    private async Task<Result> ActAsync(AlarmAction action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action.Actor, "actor");
        if (!Check(action).TryGetValue(out var allowed, out var error))
        {
            return error;
        }

        return (await SendAsync(allowed.Partition, allowed.Action, ct).ConfigureAwait(false))[0] is { } refused
            ? Result.Failure(refused)
            : Result.Success();
    }

    /// <summary>The same request for the same thing has the same id. Another thing under the id of an earlier request is not taken for done.</summary>
    private static Guid OperationId(Guid request, AlarmAction action) => PartitionOperation.RecordId(
        request,
        new Guid(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            action with { Actor = AlarmActor.System, MaxShelve = null, MayCloseWithoutReport = false }, AlarmJson.Info<AlarmAction>())).AsSpan(0, 16)),
        0);

    /// <summary>Has the owner of the partition do it; one entry per alarm, <see langword="null"/> when it was done.</summary>
    private async Task<IReadOnlyList<Error?>> SendAsync(int partition, AlarmAction action, CancellationToken ct)
    {
        var operation = action.Actor.Request is { } request ? OperationId(request, action) : Guid.NewGuid();
        using var shown = runtime.Shown.Expect(action.Alarms.Select(a => PartitionOperation.RecordId(operation, a.Value, 0)));
        PartitionOperationResult result;
        try
        {
            result = await operations.InvokeAsync(
                partition, AlarmActionHandler.OperationName, operation, JsonSerializer.SerializeToUtf8Bytes(action, AlarmJson.Info<AlarmAction>()), ct).ConfigureAwait(false);
        }
        catch (PipelineException ex) when (ex.Error.Code.Value is PipelineErrors.OperationNotConfirmedCode or PipelineErrors.OperationNotTakenCode)
        {
            return [.. action.Alarms.Select(_ => ex.Error)];
        }

        var errors = JsonSerializer.Deserialize(result.Body.Span, AlarmJson.Info<AlarmActionOutcome>())!.Errors;
        if (!result.Here)
        {
            await shown.WaitAsync(i => errors[i] is null, ShownWithin, time, ct).ConfigureAwait(false);
        }

        return [.. errors.Select(e => e?.ToError())];
    }
}
