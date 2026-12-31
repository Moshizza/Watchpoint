namespace Watchpoint.Scheduling;

/// <summary>Where the callbacks of the triggers run (spec SCH §5). The host gives the side-effect queue (PIP §9).</summary>
public interface ITriggerDispatcher
{
    /// <summary>Takes work to run it on another thread; it returns at once.</summary>
    /// <param name="owner">The owner of the trigger.</param>
    /// <param name="work">The work; it never fails, and it ends when the callback does.</param>
    /// <returns><see langword="false"/> when nothing more is taken now: it is asked again later.</returns>
    bool TryDispatch(string owner, Func<Task> work);
}

/// <summary>Runs the callbacks on the threads of the pool: where there is no side-effect queue.</summary>
public sealed class PoolTriggerDispatcher : ITriggerDispatcher
{
    /// <inheritdoc/>
    public bool TryDispatch(string owner, Func<Task> work)
    {
        _ = Task.Run(work);
        return true;
    }
}
