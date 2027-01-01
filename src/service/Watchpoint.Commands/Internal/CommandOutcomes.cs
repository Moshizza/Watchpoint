using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Commands.Internal;

/// <summary>Waits on the commands this node shows, and on its groups.</summary>
internal sealed class CommandOutcomes(CommandDirectory directory, GroupCommandCoordinator groups, TimeProvider time) : ICommandOutcomes
{
    public async Task<Command> UntilAsync(CommandId id, Func<Command, bool> until, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(until);
        var pulse = new Pulse();
        directory.Changed += Look;
        try
        {
            return await pulse.UntilAsync(() => directory.Find(id, time.GetUtcNow()), until, ct).ConfigureAwait(false);
        }
        finally
        {
            directory.Changed -= Look;
        }

        void Look(Command changed)
        {
            if (changed.Id == id)
            {
                pulse.Beat();
            }
        }
    }

    public async Task<CommandGroup> GroupUntilAsync(CommandId id, Func<CommandGroup, bool> until, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(until);
        var pulse = new Pulse();
        groups.Touched += Look;
        try
        {
            return await pulse.UntilAsync(() => groups.View(id), until, ct).ConfigureAwait(false);
        }
        finally
        {
            groups.Touched -= Look;
        }

        void Look(CommandId changed)
        {
            if (changed == id)
            {
                pulse.Beat();
            }
        }
    }

    /// <summary>Tells one waiter that there is something to look at.</summary>
    private sealed class Pulse
    {
        private TaskCompletionSource _next = New();

        public void Beat() => Volatile.Read(ref _next).TrySetResult();

        public async Task<T> UntilAsync<T>(Func<T?> read, Func<T, bool> until, CancellationToken ct)
            where T : class
        {
            while (true)
            {
                // Before looking, so that no change is missed.
                var next = New();
                Volatile.Write(ref _next, next);
                if (read() is { } now && until(now))
                {
                    return now;
                }

                await next.Task.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
