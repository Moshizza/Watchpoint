using Microsoft.Extensions.Logging;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal.Verification;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal;

/// <summary>
/// Applies the command records of each partition to its <see cref="PendingCommandStore"/> (spec CMD §6): the state machine,
/// approval expiry and the 60 s retention of finished commands. Every method runs on the worker of its partition.
/// </summary>
internal sealed class CommandProcessor
{
    private readonly PendingCommandStore[] _stores = new PendingCommandStore[Partitioning.PartitionCount];
    private readonly Dictionary<CommandId, DateTimeOffset>[] _notRestored = [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(_ => new Dictionary<CommandId, DateTimeOffset>())];
    private readonly CommandDirectory _directory;
    private readonly CommandRecordCodec _codec;
    private readonly CommandWaiters _waiters;
    private readonly CommandMetrics _metrics;
    private readonly ILogger<CommandProcessor> _logger;
    private readonly ICommandStateView? _state;
    private readonly CommandAudit? _audit;

    public CommandProcessor(CommandDirectory directory, CommandRecordCodec codec, CommandWaiters waiters, CommandMetrics metrics, ILogger<CommandProcessor> logger,
        ICommandStateView? state = null, CommandAudit? audit = null)
    {
        _audit = audit;
        _state = state;
        _directory = directory;
        _codec = codec;
        _waiters = waiters;
        _metrics = metrics;
        _logger = logger;
        for (var i = 0; i < _stores.Length; i++)
        {
            _stores[i] = new PendingCommandStore();
        }
    }

    /// <summary>The commands of all partitions.</summary>
    public CommandDirectory Directory => _directory;

    public PendingCommandStore Store(int partition) => _stores[partition];

    /// <summary>Receives the commands that become <c>Queued</c> outside a recovery replay (the dispatch, CMD §7).</summary>
    public Dispatch.ICommandQueueSink? Sink { get; set; }

    /// <summary>Receives every change of a group's child and refused children (the group coordinator, CMD §10).</summary>
    public Groups.ICommandGroupSink? GroupSink { get; set; }

    /// <summary>The verification watchers (CMD §9).</summary>
    public Verifier Verifier { get; } = new();

    /// <summary>The command in its partition's store (call on that partition's worker).</summary>
    public Command? Find(int partition, CommandId id) => _stores[partition].Find(id);

    /// <summary>
    /// Applies the records of a batch. <paramref name="emitter"/> takes the verification records (CMD §9); without one
    /// (or while recovering) watchers are registered but nothing is emitted: the deadline tick and the end of the recovery
    /// settle them. <paramref name="followed"/>: another node runs the partition, it counts and logs the transitions.
    /// </summary>
    public void OnRecords(int partition, IReadOnlyList<LogRecord> records, bool recovering = false, ICommandEmitter? emitter = null, bool followed = false)
    {
        var store = _stores[partition];
        var live = recovering ? null : emitter;
        foreach (var record in records)
        {
            store.KeysUpTo = Math.Max(store.KeysUpTo, record.Sequence);
            store.Sequence = Math.Max(store.Sequence, record.Sequence); // a record of a device that was unknown comes later (PIP §7.6)
            try
            {
                if (record.Envelope.Kind.StartsWith("command.", StringComparison.Ordinal) && _codec.Registry.CanRead(record))
                {
                    var changed = Apply(store, record, recovering, followed);
                    if (changed is { State: CommandState.Queued } queued && (followed || !recovering))
                    {
                        Sink?.Queued(queued, followed);
                    }

                    if (changed is not null)
                    {
                        Track(partition, changed, record.Envelope.Ts, live);
                    }
                }
                else if (record.Envelope.Kind == RecordKinds.Property && record.Envelope.Dev is { } device
                    && Verifier.Watches(partition, device) && _codec.Registry.CanRead(record))
                {
                    var body = record.BodyAs<PropertyRecordBody>(_codec.Registry);
                    var seen = Verifier.See(partition, device, body.Path, body.Value);
                    if (live is not null)
                    {
                        seen.ForEach(watch => Verified(partition, watch, body.Value, live));
                    }
                }
            }
            finally
            {
                // A caller waits for its record even if applying it failed (a bug, logged by the pipeline as 1641).
                _waiters.Complete(record.Envelope.Id);
            }
        }
    }

    /// <summary>Approval expiry, retention of finished commands, pruning of the node-wide view.</summary>
    public void OnTick(ICommandEmitter emitter)
    {
        var store = _stores[emitter.Partition];
        var now = emitter.Now;
        foreach (var command in store.Commands)
        {
            if (command is { State: CommandState.AwaitingApproval, Approval: { } approval } && approval.RequestExpiresAt <= now
                && store.TryEnd(command.Id, now))
            {
                var body = new CommandRejectedBody(command.Id, CommandRecordCodec.ToRecord(CommandErrors.ApprovalExpired()));
                emitter.Emit(_codec.Envelope(CommandRecordKinds.Rejected, command, body, now));
            }
            else if (store.EndRefused.Contains(command.Id))
            {
                EndRefused(store, command, emitter);
            }
        }

        Sink?.Tick(emitter);
        foreach (var watch in Verifier.TakeExpired(emitter.Partition, now))
        {
            EmitVerification(store, watch, CommandRecordKinds.Unverified, _state?.Current(watch.Device, watch.Effect.Property), emitter);
        }

        Forget(emitter.Partition, now);
    }

    /// <summary>The log refused the end of a command for good: when the command still waits for it, the next ticks end it.</summary>
    public void OnEndRefused(int partition, CommandId id, int attempt)
    {
        if (Find(partition, id) is { State: CommandState.Dispatched or CommandState.Queued } command && command.Attempt == attempt)
        {
            _stores[partition].EndRefused.Add(id);
        }
    }

    /// <summary>CMD §7.2: one that was sent ends as unknown. One that was not sent is in no queue any more and expires at its time.</summary>
    private void EndRefused(PendingCommandStore store, Command command, ICommandEmitter emitter)
    {
        if (command.State == CommandState.Dispatched && store.TryEnd(command.Id, emitter.Now))
        {
            var failure = Dispatch.DispatchServices.Failure(FailureCategory.Conflict, CommandErrors.OutcomeUnknown());
            emitter.Emit(_codec.Envelope(CommandRecordKinds.Failed, command, new CommandFailedBody(command.Id, failure), emitter.Now));
        }
        else if (command.State == CommandState.Queued && command.ExpiresAt <= emitter.Now && store.TryEnd(command.Id, emitter.Now))
        {
            emitter.Emit(_codec.Envelope(CommandRecordKinds.Expired, command, new CommandByBody(command.Id, null), emitter.Now));
        }
    }

    /// <summary>The tick of a partition another node runs: retention only. What left the store is remembered for a day, for the case that this node gains the partition and keeps its memory (STA §8.3).</summary>
    public void OnFollowedTick(int partition, DateTimeOffset now)
    {
        Forget(partition, now);
        _stores[partition].ForgetRemovedBefore(now - CommandsOptions.ReadCacheRetention);
    }

    private void Forget(int partition, DateTimeOffset now)
    {
        var store = _stores[partition];
        foreach (var finished in store.FinishedBefore(now - CommandsOptions.TerminalRetention))
        {
            store.Remove(finished.Id, now);
            Verifier.Remove(partition, finished.Id, finished.Target);
            _directory.Retire(finished, now);
        }

        _directory.Prune(now);
        GroupSink?.Prune(now - CommandsOptions.ReadCacheRetention);
    }

    /// <summary>
    /// Replaces the commands of a partition by the ones of a snapshot (recovery, before the replay). A command that is not in it stays readable
    /// until <see cref="Settle"/>: the replay may still bring it.
    /// </summary>
    public void Restore(int partition, IEnumerable<Command> commands, DateTimeOffset now)
    {
        var store = _stores[partition];
        var restored = commands.ToList();
        foreach (var held in store.Commands.ToList())
        {
            store.Remove(held.Id, now);
            Verifier.Remove(partition, held.Id, held.Target);
            _notRestored[partition][held.Id] = now;
        }

        foreach (var command in restored)
        {
            store.Put(command, command.VerifiedAt ?? command.CompletedAt ?? now);
            _directory.Publish(command);
            Remember(command);
            if (command.GroupId is not null)
            {
                GroupSink?.Changed(command);
            }

            if (command.State == CommandState.Queued)
            {
                Sink?.Restored(command);
            }

            if (command.State == CommandState.Dispatched)
            {
                Verifier.Dispatched(partition, command);
            }
            else if (command.State == CommandState.Succeeded)
            {
                Verifier.Succeeded(partition, command, command.CompletedAt ?? now);
            }
        }

        store.TakeChanges();
    }

    /// <summary>The partition has all that the log holds: a command that neither the snapshot nor the replay brought back ended on another node.</summary>
    public void Settle(int partition)
    {
        foreach (var (id, at) in _notRestored[partition].Where(n => _stores[partition].Find(n.Key) is null))
        {
            _directory.Leave(id, at);
        }

        _notRestored[partition].Clear();
    }

    /// <summary>
    /// After a recovery (CMD §8–§9): the effect of a watched command may have become visible while the node was down or
    /// during the replay, when no verification record is emitted; checks every watcher against the current state.
    /// </summary>
    public void CheckWatchers(ICommandEmitter emitter)
    {
        ArgumentNullException.ThrowIfNull(emitter);
        Verifier.OfSucceeded(emitter.Partition).ForEach(watch => VerifyIfVisible(emitter.Partition, watch, emitter));
    }

    /// <summary>Verifies a succeeded command whose effect is there now, or was reported since the dispatch and is gone again.</summary>
    private void VerifyIfVisible(int partition, Verifier.Watch watch, ICommandEmitter emitter)
    {
        var current = _state?.Current(watch.Device, watch.Effect.Property);
        if (Verifier.Matches(watch.Effect, current))
        {
            Verified(partition, watch, current, emitter);
        }
        else if (watch.Seen is { } seen)
        {
            Verified(partition, watch, seen, emitter);
        }
    }

    private void Verified(int partition, Verifier.Watch watch, Kernel.Values.WpValue? observed, ICommandEmitter emitter)
    {
        Verifier.Remove(partition, watch.Id, watch.Device);
        EmitVerification(_stores[partition], watch, CommandRecordKinds.Verified, observed, emitter);
    }

    /// <summary>Verification watchers and group progress after a command changed (CMD §9–§10).</summary>
    private void Track(int partition, Command changed, DateTimeOffset at, ICommandEmitter? live)
    {
        if (changed.State == CommandState.Dispatched)
        {
            Verifier.Dispatched(partition, changed);
        }
        else if (changed is { State: CommandState.Succeeded, Verification: not null })
        {
            var watch = Verifier.Succeeded(partition, changed, at)!;
            if (live is not null)
            {
                VerifyIfVisible(partition, watch, live);
            }
        }
        else if (CommandStateMachine.IsTerminal(changed))
        {
            Verifier.Remove(partition, changed.Id, changed.Target);
        }

        if (changed.GroupId is not null)
        {
            GroupSink?.Changed(changed);
        }
    }

    private void EmitVerification(PendingCommandStore store, Verifier.Watch watch, string kind, Kernel.Values.WpValue? observed, ICommandEmitter emitter)
    {
        if (store.Find(watch.Id) is not { State: CommandState.Succeeded } command)
        {
            return;
        }

        var kept = observed is { } value && _state is { } state ? state.ToRecord(watch.Device, watch.Effect.Property, value) : observed;
        var after = (long)Math.Max(0, (emitter.Now - (watch.SucceededAt ?? emitter.Now)).TotalMilliseconds);
        emitter.Emit(_codec.Envelope(kind, command, new CommandVerificationBody(command.Id, kept, after), emitter.Now));
    }

    /// <summary>Applies one record; returns the command it changed, if any.</summary>
    private Command? Apply(PendingCommandStore store, LogRecord record, bool recovering, bool followed)
    {
        var envelope = record.Envelope;
        var kind = envelope.Kind;
        var at = envelope.Ts;
        if (kind == CommandRecordKinds.Requested)
        {
            var requested = _codec.Body<Command>(record);
            if (store.Find(requested.Id) is not null)
            {
                return null; // the same record again (replay)
            }

            store.Put(requested, at);
            _directory.Publish(requested);
            Remember(requested);
            Log(requested, followed);
            if (!followed)
            {
                _audit?.Requested(requested, envelope);
            }

            return null;
        }

        var id = envelope.Corr.Command;
        var command = id is { } commandId ? store.Find(commandId) : null;
        if (command is null)
        {
            if (kind == CommandRecordKinds.Rejected && _codec.Body<CommandRejectedBody>(record) is { Path: { } path } refused)
            {
                // A request refused by validation: there is no command to update.
                if (!followed)
                {
                    CommandsLog.Transition(_logger, refused.Id.Value, path.Value, envelope.Dev?.Value ?? Guid.Empty, new IssuerText(refused.Issuer), CommandState.Rejected);
                    _audit?.Refused(refused, envelope);
                }

                if (refused.GroupId is { } group)
                {
                    GroupSink?.ChildRefused(group, refused.Id, envelope.Dev, at, refused.Error.Code);
                }

                return null;
            }

            Ignore(kind, id?.Value ?? Guid.Empty, "unknown", followed);
            return null;
        }

        if (CommandStateMachine.Next(command, kind) is not { } next)
        {
            if (kind != CommandRecordKinds.Requested)
            {
                Ignore(kind, command.Id.Value, command.State.ToString(), followed);
            }

            return null;
        }

        if (!followed)
        {
            Count(command, record);
        }

        var updated = Update(command, next, record) with { State = next };
        store.Moved(updated.Id);
        store.Put(updated, at);
        _directory.Publish(updated);
        Log(updated, followed);
        if (!followed)
        {
            // Also while the partition replays: what the node before did not write any more (CMD §6.1).
            _audit?.Changed(updated, record, _codec, recovering);
            if (CommandStateMachine.IsTerminal(updated))
            {
                _metrics.Finished(updated.Path.Value, updated.State, at - updated.RequestedAt);
            }
        }

        return updated;
    }

    /// <summary>The metrics and logs of an outcome, on the node that runs the partition.</summary>
    private void Count(Command command, LogRecord record)
    {
        switch (record.Envelope.Kind)
        {
            case CommandRecordKinds.Failed:
                var failure = _codec.Body<CommandFailedBody>(record).Failure;
                CommandsLog.Failed(_logger, command.Id.Value, failure.Category.ToString(), failure.MessageKey, failure.VendorCode);
                break;
            case CommandRecordKinds.TimedOut:
                CommandsLog.TimedOut(_logger, command.Id.Value, (long)command.Timeout.TotalMilliseconds);
                break;
            case CommandRecordKinds.Verified:
                _metrics.Verification("verified");
                break;
            case CommandRecordKinds.Unverified:
                _metrics.Verification("unverified");
                CommandsLog.NotVerified(_logger, command.Id.Value);
                break;
            default:
                break;
        }
    }

    private Command Update(Command command, CommandState next, LogRecord record)
    {
        var at = record.Envelope.Ts;
        switch (record.Envelope.Kind)
        {
            case CommandRecordKinds.Rejected:
                return command with { CompletedAt = at, Failure = CommandRecordCodec.ToFailure(_codec.Body<CommandRejectedBody>(record).Error) };
            case CommandRecordKinds.AwaitingApproval:
                var waiting = _codec.Body<CommandAwaitingApprovalBody>(record);
                return command with { Approval = new CommandApproval(null, null, waiting.RequestExpiresAt) };
            case CommandRecordKinds.Approved:
                var approved = _codec.Body<CommandApprovalBody>(record);
                return command with { Approval = Decided(command, approved.By, at), QueuedAt = at };
            case CommandRecordKinds.ApprovalRejected:
                var refused = _codec.Body<CommandApprovalBody>(record);
                var args = new Dictionary<string, string?>(StringComparer.Ordinal) { ["reason"] = refused.Reason };
                return command with
                {
                    Approval = Decided(command, refused.By, at),
                    CompletedAt = at,
                    Failure = new CommandFailure(FailureCategory.RefusedBySystem, "errors.commands.approval.rejected", args, null),
                };
            case CommandRecordKinds.Queued:
                var queued = _codec.Body<CommandQueuedBody>(record);
                return command with { QueuedAt = at, Priority = queued.Priority, Attempt = queued.Attempt };
            case CommandRecordKinds.Dispatched:
                var dispatched = _codec.Body<CommandDispatchedBody>(record);
                return command with { DispatchedAt = at, Attempt = dispatched.Attempt, Fence = dispatched.Fence };
            case CommandRecordKinds.Succeeded:
                return command with { CompletedAt = at };
            case CommandRecordKinds.Failed:
                return command with { CompletedAt = at, Failure = _codec.Body<CommandFailedBody>(record).Failure };
            case CommandRecordKinds.TimedOut:
            case CommandRecordKinds.Expired:
            case CommandRecordKinds.Cancelled:
                return command with { CompletedAt = at };
            case CommandRecordKinds.Verified:
            case CommandRecordKinds.Unverified:
                return command with { VerifiedAt = at };
            default:
                throw new InvalidOperationException($"No update for {record.Envelope.Kind} to {next}.");
        }
    }

    private static CommandApproval Decided(Command command, UserId by, DateTimeOffset at) =>
        new(by, at, command.Approval?.RequestExpiresAt ?? at);

    private void Remember(Command command)
    {
        if (command.ClientCommandId is { } key)
        {
            _directory.Reserve(command.Issuer.Identity, key, command.Id, command.RequestedAt, command.ClientContent);
        }
    }

    /// <summary>An outcome came when the command had left <c>Dispatched</c>, or was sent again.</summary>
    public void Late(string kind, CommandId id, CommandState? state) => Ignore(kind, id.Value, state?.ToString() ?? "unknown", followed: false);

    private void Ignore(string kind, Guid commandId, string state, bool followed)
    {
        if (followed)
        {
            return;
        }

        _metrics.Ignored(kind);
        CommandsLog.IgnoredTransition(_logger, kind, commandId, state);
    }

    private void Log(Command command, bool followed)
    {
        if (!followed)
        {
            CommandsLog.Transition(_logger, command.Id.Value, command.Path.Value, command.Target.Value, new IssuerText(command.Issuer), command.State);
        }
    }

}

/// <summary>An issuer in log messages: <c>user:&lt;id&gt;</c>, <c>automation:&lt;id&gt;</c>… (formatted only when logged).</summary>
internal readonly record struct IssuerText(CommandIssuer? Issuer)
{
    public override string ToString() => Issuer switch
    {
        CommandIssuer.User u => "user:" + u.UserId.Value,
        CommandIssuer.Automation a => "automation:" + a.AutomationId.Value,
        CommandIssuer.Script s => "script:" + s.ScriptId.Value,
        CommandIssuer.AlarmAction a => "alarm:" + a.AlarmId.Value,
        CommandIssuer.Federation f => "federation:" + f.LinkId.Value,
        _ => "system",
    };
}
