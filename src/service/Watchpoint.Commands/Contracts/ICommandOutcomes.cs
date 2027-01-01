using Watchpoint.Kernel.Ids;

namespace Watchpoint.Commands.Contracts;

/// <summary>Waits for what becomes of commands, as this node reads it from the log (spec CMD §5): it does not matter which node runs the device.</summary>
public interface ICommandOutcomes
{
    /// <summary>Waits until a command is as wanted.</summary>
    /// <param name="id">The command, accepted on this node.</param>
    /// <param name="until">Whether it is; called at every change, must be quick.</param>
    /// <param name="ct">Ends the wait.</param>
    /// <returns>The command.</returns>
    Task<Command> UntilAsync(CommandId id, Func<Command, bool> until, CancellationToken ct);

    /// <summary>Waits until a group is as wanted.</summary>
    /// <param name="id">The group, accepted on this node.</param>
    /// <param name="until">Whether it is.</param>
    /// <param name="ct">Ends the wait.</param>
    /// <returns>The group.</returns>
    Task<CommandGroup> GroupUntilAsync(CommandId id, Func<CommandGroup, bool> until, CancellationToken ct);
}
