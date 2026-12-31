namespace Watchpoint.Scheduling.Tests;

/// <summary>Runs the callbacks at once on the thread of the test, so that a test reads what fired without a wait.</summary>
internal sealed class InlineTriggerDispatcher : ITriggerDispatcher
{
    public bool TryDispatch(string owner, Func<Task> work)
    {
        _ = work();
        return true;
    }
}
