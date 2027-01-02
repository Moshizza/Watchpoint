using System.Text.Json;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal.Dispatch;

/// <summary>
/// A step of a command on the node that runs its connection, on its way to the node that runs its partition (spec CMD §7.2): that node
/// writes the record, and only then does the first one go on.
/// </summary>
/// <param name="Id">The command.</param>
/// <param name="Connection">Its connection.</param>
/// <param name="Fence">The token of the connection's lease, none on a single node.</param>
/// <param name="Attempt">The attempt.</param>
/// <param name="Kind">The record to write; <c>command.dispatched</c> asks whether the command may be sent.</param>
/// <param name="Sent">Whether it is about a command that was sent.</param>
internal sealed record DispatchStep(CommandId Id, ConnectionId Connection, ulong? Fence, int Attempt, string Kind, bool Sent = false)
{
    /// <summary>Gets why it failed; with <c>command.dispatched</c>, why it cannot be sent.</summary>
    public CommandFailure? Failure { get; init; }

    /// <summary>Gets the right that was lost while it waited (spec CMD §7.1).</summary>
    public OperationError? Refusal { get; init; }

    /// <summary>Gets how long the device took.</summary>
    public long DurationMs { get; init; }
}

/// <summary>The answer to a step.</summary>
/// <param name="Go">Whether the command is to be sent.</param>
internal sealed record DispatchAnswer(bool Go);

/// <summary>Runs the steps on the worker of the partition (spec CMD §7.2): it checks the state and that the asking node still has the connection.</summary>
internal sealed class DispatchOperationHandler(CommandProcessor processor, CommandRecordCodec codec, IWorkOwnership? ownership = null) : IPartitionOperationHandler
{
    /// <summary>The name of the operation.</summary>
    public const string OperationName = "commands.dispatch";

    public string Name => OperationName;

    public PartitionOperationAnswer Run(PartitionContext context, PartitionOperation operation) => Run(new PartitionEmitter(context), operation);

    /// <summary>The id of the record that lets a command be sent.</summary>
    internal static Guid SentRecord(Guid operation, CommandId id) => PartitionOperation.RecordId(operation, id.Value, 0);

    internal PartitionOperationAnswer Run(ICommandEmitter emitter, PartitionOperation operation)
    {
        var step = JsonSerializer.Deserialize(operation.Request.Span, CommandRecordCodec.Info<DispatchStep>())!;
        var ends = step.Kind != CommandRecordKinds.Dispatched;
        var go = ends ? Finish(emitter, operation, step) : Begin(emitter, operation, step);
        var partition = emitter.Partition;
        return new PartitionOperationAnswer(
            JsonSerializer.SerializeToUtf8Bytes(new DispatchAnswer(go), CommandRecordCodec.Info<DispatchAnswer>()),
            Refused: ends ? () => processor.OnEndRefused(partition, step.Id, step.Attempt) : null);
    }

    /// <summary>CMD §7 step 4: expires it, ends it, or writes that it is sent.</summary>
    private bool Begin(ICommandEmitter emitter, PartitionOperation operation, DispatchStep step)
    {
        var known = processor.Find(emitter.Partition, step.Id);
        if (operation.IsRecorded(SentRecord(operation.Id, step.Id)))
        {
            // Written before the owner changed: the asking node did not hear it and has not sent it. Unless it was settled since then.
            return known is { State: CommandState.Dispatched } && known.Attempt == step.Attempt && known.Fence == step.Fence;
        }

        if (known is not { State: CommandState.Queued } command || command.Attempt != step.Attempt
            || (ownership is { IsClustered: true } && (step.Fence is null || ownership.ConnectionFence(step.Connection) > step.Fence)))
        {
            return false; // cancelled, expired or sent meanwhile, or another node runs the connection now and has the command in its queue
        }

        if (command.ExpiresAt <= emitter.Now)
        {
            Emit(CommandRecordKinds.Expired, new CommandByBody(command.Id, null));
            return false;
        }

        if (step.Failure is { } failure)
        {
            Emit(CommandRecordKinds.Failed, new CommandFailedBody(command.Id, failure));
            return false;
        }

        if (step.Refusal is { } refusal)
        {
            Emit(CommandRecordKinds.Rejected, new CommandRejectedBody(command.Id, CommandRecordCodec.ToRecord(refusal.ToError())));
            return false;
        }

        Write(emitter, operation, CommandRecordKinds.Dispatched, command, new CommandDispatchedBody(command.Id, command.Attempt, DispatchServices.Node, step.Fence), 0);
        return true;

        void Emit<TBody>(string kind, TBody body) => Write(emitter, operation, kind, command, body, 1);
    }

    /// <summary>The end of a command: never sent, or what came of it.</summary>
    private bool Finish(ICommandEmitter emitter, PartitionOperation operation, DispatchStep step)
    {
        if (operation.IsRecorded(PartitionOperation.RecordId(operation.Id, step.Id.Value, 1)))
        {
            return false;
        }

        var command = processor.Find(emitter.Partition, step.Id);
        var sent = command is { State: CommandState.Dispatched } && command.Attempt == step.Attempt && command.Fence == step.Fence;
        if (command is null || !(sent || (!step.Sent && command.State == CommandState.Queued)))
        {
            // Settled without it, or sent again by another node: this result comes too late.
            processor.Late(step.Kind, step.Id, command?.State);
            return false;
        }

        // Marked as sent and then not sent: the state machine knows no expiry of it any more.
        var kind = sent && step.Kind == CommandRecordKinds.Expired ? CommandRecordKinds.TimedOut : step.Kind;
        switch (kind)
        {
            case CommandRecordKinds.Succeeded:
                Write(emitter, operation, kind, command, new CommandSucceededBody(command.Id, step.DurationMs), 1);
                break;
            case CommandRecordKinds.Failed:
                Write(emitter, operation, kind, command, new CommandFailedBody(command.Id, step.Failure!), 1);
                break;
            case CommandRecordKinds.Queued:
                // Only one that was written down as sent goes back; one that still waits is in the queue already.
                if (sent)
                {
                    Write(emitter, operation, kind, command, new CommandQueuedBody(command.Id, command.Priority, command.Attempt + 1), 1);
                }

                break;
            case CommandRecordKinds.Expired:
                Write(emitter, operation, kind, command, new CommandByBody(command.Id, null), 1);
                break;
            case CommandRecordKinds.TimedOut:
                Write(emitter, operation, kind, command, new CommandIdBody(command.Id), 1);
                break;
            default:
                throw new InvalidOperationException($"No step {kind}.");
        }

        return false;
    }

    private void Write<TBody>(ICommandEmitter emitter, PartitionOperation operation, string kind, Command command, TBody body, int index) =>
        emitter.Emit(codec.Envelope(kind, command, body, emitter.Now) with { Id = PartitionOperation.RecordId(operation.Id, command.Id.Value, index) });
}
