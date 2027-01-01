using System.Collections.Concurrent;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal;

/// <summary>
/// The node-wide view of commands, readable from any thread (spec CMD §5 <c>Get</c>, step 1): the current value of every
/// active command (written only by the partition that owns it), finished commands for 24 h, what this node accepted and has not
/// read from the log yet (spec CMD §8.1), and the idempotency keys.
/// </summary>
internal sealed class CommandDirectory(CommandsOptions options)
{
    private static readonly TimeSpan _pruneEvery = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<CommandId, Command> _active = new();
    private readonly ConcurrentDictionary<CommandId, (Command Command, DateTimeOffset Until)> _recent = new();
    private readonly ConcurrentDictionary<CommandId, (Command Command, DateTimeOffset Until)> _accepted = new();
    private readonly ConcurrentDictionary<(UserId Identity, string Key), (CommandId Id, DateTimeOffset At, string? Content, int? Asked)> _keys = new();
    private long _lastPruneTicks = long.MinValue;

    /// <summary>Whether the keys below are all there are (spec CMD §8.2).</summary>
    public ClientKeyCoverage Keys { get; } = new();

    public Command? Find(CommandId id, DateTimeOffset now)
    {
        if (_active.TryGetValue(id, out var active))
        {
            return active;
        }

        if (_recent.TryGetValue(id, out var recent) && recent.Until > now)
        {
            return recent.Command;
        }

        return _accepted.TryGetValue(id, out var accepted) && accepted.Until > now ? accepted.Command : null;
    }

    /// <summary>Raised on every new value of a command (request and each transition), on the thread of its partition (live topics, CMD §11).</summary>
    public event Action<Command>? Changed;

    public void Publish(Command command)
    {
        _active[command.Id] = command;
        _accepted.TryRemove(command.Id, out _);
        Changed?.Invoke(command);
    }

    /// <summary>The owner of the partition accepted a command: it is known here as the owner answered, until its records are read.</summary>
    public void Accept(Command command, DateTimeOffset now)
    {
        _accepted[command.Id] = (command, now + CommandsOptions.ReadCacheRetention);
        if (_active.ContainsKey(command.Id) || _recent.ContainsKey(command.Id))
        {
            // Read already, or at this moment.
            _accepted.TryRemove(command.Id, out _);
        }
    }

    /// <summary>Every command readable now: the active ones, the finished ones of the last 24 h and the accepted ones that were not read yet.</summary>
    public IEnumerable<Command> All(DateTimeOffset now)
    {
        foreach (var command in _active.Values)
        {
            yield return command;
        }

        foreach (var (id, recent) in _recent)
        {
            if (recent.Until > now && !_active.ContainsKey(id))
            {
                yield return recent.Command;
            }
        }

        foreach (var (id, accepted) in _accepted)
        {
            if (accepted.Until > now && !_active.ContainsKey(id) && !_recent.ContainsKey(id))
            {
                yield return accepted.Command;
            }
        }
    }

    /// <summary>The command left its pending store: it stays readable for 24 h.</summary>
    public void Retire(Command command, DateTimeOffset now)
    {
        _recent[command.Id] = (command, now + CommandsOptions.ReadCacheRetention);
        _active.TryRemove(command.Id, out _);
    }

    /// <summary>
    /// This node read all that the log holds of a partition: an accepted command it did not find ended on the owner, in a way this node does not know.
    /// </summary>
    public void DropUnread(int partition)
    {
        foreach (var (id, accepted) in _accepted)
        {
            if (Partitioning.Of(accepted.Command.Target) == partition)
            {
                _accepted.TryRemove(id, out _);
            }
        }
    }

    /// <summary>
    /// The command is not in its partition any more, and this node did not see it leave: what is known of its end stays readable, but a command
    /// that was open here ended in a way this node does not know.
    /// </summary>
    public void Leave(CommandId id, DateTimeOffset now)
    {
        if (_active.TryGetValue(id, out var known) && CommandStateMachine.IsTerminal(known))
        {
            Retire(known, now);
        }
        else
        {
            _active.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// The command that holds a key now, and the hash of what was requested (<see langword="null"/>: not recorded). Only one whose record is in the log:
    /// until then nobody may be told that the command was accepted.
    /// </summary>
    public (CommandId Id, string? Content)? FindKey(UserId identity, string key, DateTimeOffset now) =>
        _keys.TryGetValue((identity, key), out var entry) && entry.Asked is null && entry.At + options.IdempotencyWindow > now ? (entry.Id, entry.Content) : null;

    /// <summary>Reserves a key for <paramref name="id"/>; returns the command that holds it already, if any.</summary>
    /// <param name="identity">Who asked.</param>
    /// <param name="key">The key.</param>
    /// <param name="id">The command.</param>
    /// <param name="at">When it was asked for.</param>
    /// <param name="content">The hash of what was asked for.</param>
    /// <param name="asked">The partition whose worker is about to write the record; <see langword="null"/>: the record is in the log. What the same worker asked
    /// for before and is not in the log never will be: the log refused it, or the partition was away since.</param>
    public (CommandId Id, string? Content)? Reserve(UserId identity, string key, CommandId id, DateTimeOffset at, string? content, int? asked = null)
    {
        while (true)
        {
            if (_keys.TryGetValue((identity, key), out var entry))
            {
                var given = entry.Asked is null || (asked is not null && (entry.Id == id || entry.Asked != asked));
                if (entry.At + options.IdempotencyWindow > at && given)
                {
                    return entry.Id == id ? null : (entry.Id, entry.Content);
                }

                if (_keys.TryUpdate((identity, key), (id, at, content, asked), entry))
                {
                    return null;
                }

                continue;
            }

            if (_keys.TryAdd((identity, key), (id, at, content, asked)))
            {
                return null;
            }
        }
    }

    /// <summary>Drops finished commands older than 24 h and keys older than the idempotency window (at most once a minute).</summary>
    public void Prune(DateTimeOffset now)
    {
        var last = Interlocked.Read(ref _lastPruneTicks);
        if (last != long.MinValue && now.UtcTicks - last < _pruneEvery.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastPruneTicks, now.UtcTicks, last) != last)
        {
            return;
        }

        foreach (var (id, recent) in _recent)
        {
            if (recent.Until <= now)
            {
                _recent.TryRemove(id, out _);
            }
        }

        foreach (var (id, accepted) in _accepted)
        {
            if (accepted.Until <= now)
            {
                _accepted.TryRemove(id, out _);
            }
        }

        foreach (var (key, entry) in _keys)
        {
            if (entry.At + options.IdempotencyWindow <= now)
            {
                _keys.TryRemove(key, out _);
            }
        }
    }
}
