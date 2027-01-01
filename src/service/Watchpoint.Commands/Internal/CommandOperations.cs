using System.Text.Json;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal;

/// <summary>What is asked of the partition of a command.</summary>
internal enum CommandOperationVerb
{
    /// <summary>Record a command that passed the checks.</summary>
    Request,

    /// <summary>Record a request that a check refused.</summary>
    Refuse,

    /// <summary>Cancel.</summary>
    Cancel,

    /// <summary>Approve.</summary>
    Approve,

    /// <summary>Refuse the approval.</summary>
    Reject,
}

/// <summary>
/// An operation on commands of one partition, on its way to the node that runs the partition (spec CMD §6.2). Everything that depends on
/// rights was decided on the node of the person and is in here.
/// </summary>
/// <param name="Verb">What to do.</param>
/// <param name="Items">The commands: several only for the children of a group.</param>
internal sealed record CommandOperation(CommandOperationVerb Verb, IReadOnlyList<CommandOperationItem> Items);

/// <summary>One command of an operation.</summary>
/// <param name="Id">The command.</param>
internal sealed record CommandOperationItem(CommandId Id)
{
    /// <summary>Gets the command to record.</summary>
    public Command? Command { get; init; }

    /// <summary>Gets the refused request to record.</summary>
    public CommandRejectedBody? Refusal { get; init; }

    /// <summary>Gets the target of a refused request.</summary>
    public DeviceId? Target { get; init; }

    /// <summary>Gets the correlation of a refused request.</summary>
    public RecordCorrelation? Correlation { get; init; }

    /// <summary>Gets when a refused request was made.</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>Gets who cancels, approves or rejects.</summary>
    public UserId? By { get; init; }

    /// <summary>Gets what cancels: a person, script or automation.</summary>
    public CommandIssuer? Issuer { get; init; }

    /// <summary>Gets why an approval is refused.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets the state the person's node knows, for a command the partition has forgotten.</summary>
    public CommandState Known { get; init; }

    /// <summary>Gets why the approver may not decide.</summary>
    public OperationError? Denied { get; init; }

    /// <summary>Gets why nobody can approve the command any more (spec CMD §7.1).</summary>
    public OperationError? Lost { get; init; }
}

/// <summary>The outcome of an operation.</summary>
/// <param name="Items">One entry per command, in the order of the request.</param>
internal sealed record CommandOperationOutcome(IReadOnlyList<CommandOperationResult> Items);

/// <summary>The outcome for one command.</summary>
/// <param name="Error">Why not, or <see langword="null"/>.</param>
/// <param name="State">The state of the command.</param>
/// <param name="Recorded">Whether records were written now.</param>
/// <param name="Holder">The command that has the client key already.</param>
/// <param name="HolderContent">The hash of what that one asked for.</param>
/// <param name="Known">The command as the owner knows it, when a request was recorded before: the node that asks may not have read it.</param>
internal sealed record CommandOperationResult(
    OperationError? Error = null, CommandState State = CommandState.Requested, bool Recorded = false, CommandId? Holder = null, string? HolderContent = null,
    Command? Known = null);

/// <summary>Runs the operations on commands on the worker of their partition (spec CMD §6.2, PIP §8.3): it checks the state, not the rights.</summary>
internal sealed class CommandOperationHandler(CommandProcessor processor, CommandDirectory directory, CommandRecordCodec codec) : IPartitionOperationHandler
{
    /// <summary>The name of the operation.</summary>
    public const string OperationName = "commands.operation";

    public string Name => OperationName;

    public IReadOnlyList<string> RepeatedKinds => ["command.*"];

    public PartitionOperationAnswer? Run(PartitionContext context, PartitionOperation operation) => Run(new PartitionEmitter(context), operation);

    /// <summary>The last record an operation writes for a command when it is done.</summary>
    internal static Guid LastRecord(Guid operation, CommandOperationVerb verb, CommandId id) => PartitionOperation.RecordId(operation, id.Value, verb == CommandOperationVerb.Request ? 1 : 0);

    internal PartitionOperationAnswer? Run(ICommandEmitter emitter, PartitionOperation operation)
    {
        var asked = JsonSerializer.Deserialize(operation.Request.Span, CommandRecordCodec.Info<CommandOperation>())!;
        if (asked.Verb == CommandOperationVerb.Request && !directory.Keys.IsComplete && asked.Items.Any(item => MayBeRepeated(emitter, operation, item.Command!)))
        {
            return null; // not before the keys are read (CMD §8.2)
        }

        var results = asked.Items.Select(item => asked.Verb switch
        {
            CommandOperationVerb.Request => Request(emitter, operation, item.Command!),
            CommandOperationVerb.Refuse => Refuse(emitter, operation, item),
            CommandOperationVerb.Cancel => Cancel(emitter, operation, item),
            _ => Decide(emitter, operation, item, asked.Verb == CommandOperationVerb.Approve),
        }).ToList();
        return new PartitionOperationAnswer(JsonSerializer.SerializeToUtf8Bytes(new CommandOperationOutcome(results), CommandRecordCodec.Info<CommandOperationOutcome>()));
    }

    /// <summary>Whether the command has a key and this node knows nothing of either.</summary>
    private bool MayBeRepeated(ICommandEmitter emitter, PartitionOperation operation, Command command) =>
        command.ClientCommandId is { } key && directory.FindKey(command.Issuer.Identity, key, emitter.Now) is null
        && !Recorded(operation, command.Id) && processor.Find(emitter.Partition, command.Id) is null;

    private CommandOperationResult Request(ICommandEmitter emitter, PartitionOperation operation, Command command)
    {
        if (Recorded(operation, command.Id) || processor.Find(emitter.Partition, command.Id) is not null)
        {
            return new CommandOperationResult(State: StateOf(emitter, command.Id), Known: command.GroupId is null ? directory.Find(command.Id, emitter.Now) : null);
        }

        // A node that comes back late asks for a child that was asked for in its place (CMD §10).
        if (command.GroupId is { } group && processor.GroupSink?.ChildOf(group, command.Target) is { } child)
        {
            return new CommandOperationResult(State: child);
        }

        // Only an accepted command holds its client key, and only one does: the requests of the same content all come here.
        if (command.ClientCommandId is { } key
            && directory.Reserve(command.Issuer.Identity, key, command.Id, command.RequestedAt, command.ClientContent, emitter.Partition) is { } holder)
        {
            return new CommandOperationResult(State: StateOf(emitter, holder.Id), Holder: holder.Id, HolderContent: holder.Content, Known: directory.Find(holder.Id, emitter.Now));
        }

        // command.requested and the first state record in one batch (CMD §6).
        Emit(emitter, operation, CommandRecordKinds.Requested, command, command, command.RequestedAt, 0);
        emitter.Emit(codec.FirstState(command, command.RequestedAt) with { Id = PartitionOperation.RecordId(operation.Id, command.Id.Value, 1) });
        return new CommandOperationResult(State: command.Approval is null ? CommandState.Queued : CommandState.AwaitingApproval, Recorded: true);
    }

    private CommandOperationResult Refuse(ICommandEmitter emitter, PartitionOperation operation, CommandOperationItem item)
    {
        var recorded = Recorded(operation, item.Id)
            || (item.Refusal!.GroupId is { } group && processor.GroupSink?.ChildOf(group, item.Target!.Value) is not null);
        if (!recorded)
        {
            emitter.Emit(codec.Rejection(item.Refusal!, item.Target!.Value, item.Correlation, item.At) with { Id = PartitionOperation.RecordId(operation.Id, item.Id.Value, 0) });
        }

        return new CommandOperationResult(State: CommandState.Rejected, Recorded: !recorded);
    }

    private CommandOperationResult Cancel(ICommandEmitter emitter, PartitionOperation operation, CommandOperationItem item)
    {
        if (Recorded(operation, item.Id))
        {
            return new CommandOperationResult(State: CommandState.Cancelled);
        }

        var command = processor.Find(emitter.Partition, item.Id);
        if (command is not { State: CommandState.Queued or CommandState.AwaitingApproval })
        {
            return Refused(CommandErrors.CancelTooLate(command?.State ?? item.Known));
        }

        Emit(emitter, operation, CommandRecordKinds.Cancelled, command, new CommandByBody(item.Id, item.By, item.Issuer), emitter.Now, 0);
        return new CommandOperationResult(State: CommandState.Cancelled, Recorded: true);
    }

    private CommandOperationResult Decide(ICommandEmitter emitter, PartitionOperation operation, CommandOperationItem item, bool approve)
    {
        var decided = approve ? CommandState.Queued : CommandState.Rejected;
        if (Recorded(operation, item.Id))
        {
            return item.Lost is null ? new CommandOperationResult(State: decided) : new CommandOperationResult(item.Lost, CommandState.Rejected);
        }

        var command = processor.Find(emitter.Partition, item.Id);
        if (command is not { State: CommandState.AwaitingApproval, Approval: { } approval })
        {
            return Refused(CommandErrors.ApprovalNotPending(command?.State ?? item.Known));
        }

        if (command.Issuer.Identity == item.By)
        {
            return Refused(CommandErrors.ApprovalSelfForbidden());
        }

        if (emitter.Now >= approval.RequestExpiresAt)
        {
            return Refused(CommandErrors.ApprovalExpired());
        }

        if (item.Denied is { } denied)
        {
            return new CommandOperationResult(denied, command.State);
        }

        if (approve && item.Lost is { } lost)
        {
            // Nobody can approve it any more: it ends here, and the approver is told why.
            Emit(emitter, operation, CommandRecordKinds.Rejected, command, new CommandRejectedBody(item.Id, CommandRecordCodec.ToRecord(lost.ToError())), emitter.Now, 0);
            return new CommandOperationResult(lost, CommandState.Rejected, Recorded: true);
        }

        Emit(emitter, operation, approve ? CommandRecordKinds.Approved : CommandRecordKinds.ApprovalRejected, command,
            new CommandApprovalBody(item.Id, item.By!.Value, item.Reason), emitter.Now, 0);
        return new CommandOperationResult(State: decided, Recorded: true);
    }

    private static bool Recorded(PartitionOperation operation, CommandId id) => operation.IsRecorded(PartitionOperation.RecordId(operation.Id, id.Value, 0));

    private static CommandOperationResult Refused(Error error) => new(OperationError.From(error));

    private void Emit<TBody>(ICommandEmitter emitter, PartitionOperation operation, string kind, Command command, TBody body, DateTimeOffset at, int index) =>
        emitter.Emit(codec.Envelope(kind, command, body, at) with { Id = PartitionOperation.RecordId(operation.Id, command.Id.Value, index) });

    private CommandState StateOf(ICommandEmitter emitter, CommandId id) => directory.Find(id, emitter.Now)?.State ?? CommandState.Requested;
}
