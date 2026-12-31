using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Commands.Internal;

/// <summary>
/// The commands of one partition that are not finished, or finished less than 60 s ago (spec CMD §6). Used only on the
/// partition's worker. Tracks what changed since the last snapshot collection (snapshot kind <c>command</c>).
/// </summary>
internal sealed class PendingCommandStore
{
    private readonly Dictionary<CommandId, Command> _commands = [];
    private readonly Dictionary<CommandId, DateTimeOffset> _finishedAt = [];
    private readonly HashSet<CommandId> _dirty = [];
    private readonly Dictionary<CommandId, DateTimeOffset> _removed = [];

    public int Count => _commands.Count;

    /// <summary>The last sequence applied to the store.</summary>
    public long Sequence { get; set; }

    /// <summary>Up to where this node knows the client keys of the partition: it applied the records, or they were or will be read (CMD §8.2).</summary>
    public long KeysUpTo { get; set; }

    /// <summary>Commands whose approval-expiry rejection was emitted but not applied yet.</summary>
    public HashSet<CommandId> Expiring { get; } = [];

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
        Expiring.Remove(id);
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
