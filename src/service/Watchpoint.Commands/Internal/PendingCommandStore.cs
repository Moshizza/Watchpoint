using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Commands.Internal;

/// <summary>
/// The commands of one partition that are not finished, or finished less than 60 s ago (spec CMD §6). Used only on the
/// partition's worker. Tracks what changed since the last snapshot collection (snapshot kind <c>command</c>).
/// </summary>
internal sealed class PendingCommandStore
{
    /// <summary>The pause before the end of a command that the log refused is written again.</summary>
    internal static readonly TimeSpan EndAgain = TimeSpan.FromMinutes(1);

    private readonly Dictionary<CommandId, Command> _commands = [];
    private readonly Dictionary<CommandId, DateTimeOffset> _ending = [];
    private readonly Dictionary<CommandId, DateTimeOffset> _finishedAt = [];
    private readonly HashSet<CommandId> _dirty = [];
    private readonly Dictionary<CommandId, DateTimeOffset> _removed = [];

    public int Count => _commands.Count;

    /// <summary>The last sequence applied to the store.</summary>
    public long Sequence { get; set; }

    /// <summary>Up to where this node knows the client keys of the partition: it applied the records, or they were or will be read (CMD §8.2).</summary>
    public long KeysUpTo { get; set; }

    /// <summary>The sent or queued commands whose end the log refused for good (spec CMD §7.2).</summary>
    public HashSet<CommandId> EndRefused { get; } = [];

    /// <summary>
    /// Whether the service may write the end of a command now. The record is in the log and applied before the partition does anything else; when the command is
    /// still there afterwards, the log refused the record, and the next try is <see cref="EndAgain"/> later.
    /// </summary>
    public bool TryEnd(CommandId id, DateTimeOffset now)
    {
        if (_ending.TryGetValue(id, out var last) && last + EndAgain > now)
        {
            return false;
        }

        _ending[id] = now;
        return true;
    }

    /// <summary>The state of a command changed: its end is not under way any more.</summary>
    public void Moved(CommandId id)
    {
        _ending.Remove(id);
        EndRefused.Remove(id);
    }

    public IEnumerable<Command> Commands => _commands.Values;

    public Command? Find(CommandId id) => _commands.GetValueOrDefault(id);

    public void Put(Command command, DateTimeOffset at)
    {
        _commands[command.Id] = command;
        _dirty.Add(command.Id);
        _removed.Remove(command.Id);
        if (CommandStateMachine.IsTerminal(command))
        {
            _finishedAt.TryAdd(command.Id, at);
        }
    }

    /// <summary>The finished commands older than <paramref name="before"/>.</summary>
    public List<Command> FinishedBefore(DateTimeOffset before) =>
        [.. _finishedAt.Where(f => f.Value <= before).Select(f => _commands[f.Key])];

    public void Remove(CommandId id, DateTimeOffset at)
    {
        _commands.Remove(id);
        _finishedAt.Remove(id);
        Moved(id);
        _dirty.Remove(id);
        _removed[id] = at;
    }

    /// <summary>Drops the removals of long ago from the changes: the node that runs the partition wrote them.</summary>
    public void ForgetRemovedBefore(DateTimeOffset before)
    {
        foreach (var (id, _) in _removed.Where(r => r.Value <= before))
        {
            _removed.Remove(id);
        }
    }

    /// <summary>The changes since the previous call: upserts and removals.</summary>
    public (List<Command> Upserts, List<CommandId> Removed) TakeChanges()
    {
        var upserts = _dirty.Select(id => _commands[id]).ToList();
        var removed = _removed.Keys.ToList();
        _dirty.Clear();
        _removed.Clear();
        return (upserts, removed);
    }
}
