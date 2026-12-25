using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>
/// What became of the commands of the runs, from their records in <c>WP_LOG</c> (spec AUT §7.3): the same while the run goes on, after a restart and on another
/// node, whichever node runs the device.
/// </summary>
internal sealed class CommandResults
{
    /// <summary>The records it needs.</summary>
    public static readonly IReadOnlyList<string> Kinds =
    [
        CommandRecordKinds.Requested, CommandRecordKinds.Rejected, CommandRecordKinds.ApprovalRejected, CommandRecordKinds.Succeeded, CommandRecordKinds.Failed,
        CommandRecordKinds.TimedOut, CommandRecordKinds.Expired, CommandRecordKinds.Cancelled, CommandRecordKinds.Verified, CommandRecordKinds.Unverified,
    ];

    private readonly Lock _gate = new();
    private readonly Dictionary<AutomationRunId, Dictionary<CommandId, Seen>> _runs = [];
    private readonly Dictionary<AutomationRunId, TaskCompletionSource> _pulses = [];

    /// <summary>Takes a record of a command.</summary>
    /// <param name="record">The record.</param>
    /// <param name="registry">The record kinds.</param>
    /// <param name="wanted">Whether a run can still ask for it.</param>
    public void Observe(LogRecord record, ILogRecordTypeRegistry registry, Func<AutomationRunId, bool> wanted)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(wanted);
        var e = record.Envelope;
        if (e.Corr is not { AutomationRun: { } run, Command: { } id } || !wanted(run) || !registry.CanRead(record))
        {
            return;
        }

        lock (_gate)
        {
            if (!_runs.TryGetValue(run, out var commands))
            {
                _runs[run] = commands = [];
            }

            var before = commands.GetValueOrDefault(id) ?? new Seen(record.Sequence);
            commands[id] = e.Kind switch
            {
                CommandRecordKinds.Requested when record.BodyAs<Command>(registry) is var c => before with { Taken = true, Group = c.GroupId, Key = c.ClientCommandId, Verifies = c.Verification is not null },
                CommandRecordKinds.Rejected when record.BodyAs<CommandRejectedBody>(registry) is var r => before with { End = CommandState.Rejected, Group = before.Group ?? r.GroupId, Error = r.Error.Code },
                CommandRecordKinds.ApprovalRejected => before with { End = CommandState.Rejected },
                _ => before with { End = Enum.Parse<CommandState>(e.Kind["command.".Length..], ignoreCase: true) },
            };
        }

        Pulse(run);
    }

    /// <summary>The single command a step sent, if the log has it.</summary>
    /// <param name="run">The run.</param>
    /// <param name="key">The key of the step.</param>
    /// <returns>The command, or <see langword="null"/>.</returns>
    public CommandId? Find(AutomationRunId run, string key)
    {
        lock (_gate)
        {
            return _runs.TryGetValue(run, out var commands) && commands.FirstOrDefault(c => c.Value.Key == key && c.Value.Group is null) is { Value: not null } found ? found.Key : null;
        }
    }

    /// <summary>The refusal of a single command, which has no record of its request.</summary>
    /// <param name="run">The run.</param>
    /// <param name="after">The step looked at began after this record.</param>
    /// <returns>Why, or <see langword="null"/>.</returns>
    public string? RefusalAfter(AutomationRunId run, long after)
    {
        lock (_gate)
        {
            return _runs.TryGetValue(run, out var commands)
                ? commands.Values.FirstOrDefault(c => !c.Taken && c.Group is null && c.End == CommandState.Rejected && c.First > after)?.Error
                : null;
        }
    }

    /// <summary>The result of what a step sent.</summary>
    /// <param name="run">The run.</param>
    /// <param name="sent">What it sent.</param>
    /// <param name="until">What the step waits for.</param>
    /// <param name="expired">Whether its time is over: who has not answered failed.</param>
    /// <returns>The result; <see langword="null"/>: not yet.</returns>
    public StepResult? Of(AutomationRunId run, SentCommand sent, CommandAwait until, bool expired)
    {
        ArgumentNullException.ThrowIfNull(sent);
        lock (_gate)
        {
            var commands = _runs.TryGetValue(run, out var known) ? known : [];
            var own = commands.Where(c => sent.Group ? c.Value.Group == sent.Id : c.Key == sent.Id).Select(c => c.Value).ToList();
            var succeeded = own.Count(c => c.Did(until) == true);
            var failed = own.Where(c => c.Did(until) == false).ToList();
            if (succeeded + failed.Count < sent.Count && !expired)
            {
                return null;
            }

            return new StepResult(succeeded, sent.Count - succeeded, succeeded == sent.Count ? null
                : failed.Count > 0 ? failed[0].Error ?? (failed[0].End is CommandState.TimedOut or CommandState.Expired ? AutomationErrors.StepTimedOut : AutomationErrors.StepCommandFailed)
                : AutomationErrors.StepTimedOut);
        }
    }

    /// <summary>A task that ends when something changes for a run. Asked for before looking, so that no change is missed.</summary>
    /// <param name="run">The run.</param>
    /// <returns>The task.</returns>
    public Task NextChange(AutomationRunId run)
    {
        lock (_gate)
        {
            if (!_pulses.TryGetValue(run, out var pulse))
            {
                _pulses[run] = pulse = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return pulse.Task;
        }
    }

    /// <summary>Wakes who waits for a run.</summary>
    /// <param name="run">The run.</param>
    public void Pulse(AutomationRunId run)
    {
        TaskCompletionSource? pulse;
        lock (_gate)
        {
            _pulses.Remove(run, out pulse);
        }

        pulse?.TrySetResult();
    }

    /// <summary>Forgets a run that ended.</summary>
    /// <param name="run">The run.</param>
    public void Forget(AutomationRunId run)
    {
        lock (_gate)
        {
            _runs.Remove(run);
        }

        Pulse(run);
    }

    /// <summary>A command of a run.</summary>
    /// <param name="First">The first record seen of it.</param>
    /// <param name="Taken">Whether the command service took it.</param>
    /// <param name="Group">Its group.</param>
    /// <param name="Key">Its key.</param>
    /// <param name="Verifies">Whether the state of the device is to show it.</param>
    /// <param name="End">The last outcome recorded.</param>
    /// <param name="Error">Why it was refused.</param>
    private sealed record Seen(long First, bool Taken = false, CommandId? Group = null, string? Key = null, bool Verifies = false, CommandState? End = null, string? Error = null)
    {
        /// <summary>Whether it did what the step waits for; <see langword="null"/>: not known yet.</summary>
        public bool? Did(CommandAwait until) => until switch
        {
            CommandAwait.Accepted when Taken => true,
            CommandAwait.Verified when End == CommandState.Succeeded => Verifies ? null : true,
            CommandAwait.Verified when End == CommandState.Unverified => false,
            _ => End switch
            {
                null => null,
                CommandState.Succeeded or CommandState.Verified or CommandState.Unverified => true,
                _ => false,
            },
        };
    }
}
