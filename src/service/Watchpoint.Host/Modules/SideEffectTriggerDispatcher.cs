using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scheduling;

namespace Watchpoint.Host.Modules;

/// <summary>
/// The callbacks of the time triggers run through the side-effect queue (spec SCH §5, PIP §9). One that takes long gives its worker back
/// and goes on by itself, so that a few of them do not hold up all the others; the trigger service ends it at its own limit.
/// </summary>
/// <param name="queue">The queue.</param>
/// <param name="time">The clock.</param>
public sealed class SideEffectTriggerDispatcher(ISideEffectQueue queue, TimeProvider time) : ITriggerDispatcher
{
    /// <summary>How long a callback holds a worker at most.</summary>
    public static readonly TimeSpan HoldsWorker = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public bool TryDispatch(string owner, Func<Task> work) => queue.TryEnqueue(new SideEffect(Guid.CreateVersion7(), SideEffectClass.Background, "trigger." + owner,
        ct => Task.WhenAny(Task.Run(work, CancellationToken.None), Task.Delay(HoldsWorker, time, ct)), HoldsWorker * 2));
}
