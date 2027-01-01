using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Host;

/// <summary>
/// Invocations that arrived while their script was not deployed (host down, restarting, script being redeployed), SCR §5:
/// at most <c>capacity</c> per script, the oldest dropped (completed as skipped). Not thread-safe: the manager locks around it.
/// </summary>
internal sealed class EventBuffer(int capacity)
{
    private readonly Dictionary<Guid, Queue<Buffered>> _scripts = [];

    /// <summary>Gets the invocations dropped because a buffer was full.</summary>
    public long Dropped { get; private set; }

    /// <summary>Buffers an invocation; its task completes when it is delivered, skipped or dropped.</summary>
    public Task<ScriptInvocationResult> Add(ScriptInvocation invocation)
    {
        if (!_scripts.TryGetValue(invocation.ScriptId, out var queue))
        {
            _scripts[invocation.ScriptId] = queue = new Queue<Buffered>();
        }

        if (queue.Count >= capacity)
        {
            Dropped++;
            queue.Dequeue().Done.TrySetResult(ScriptResults.Skipped(ScriptErrors.LimitQueue, "The buffer of the script was full; the oldest event was dropped."));
        }

        var buffered = new Buffered(invocation, new TaskCompletionSource<ScriptInvocationResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        queue.Enqueue(buffered);
        return buffered.Done.Task;
    }

    /// <summary>Gets the buffered invocations of a script.</summary>
    public int Count(Guid scriptId) => _scripts.TryGetValue(scriptId, out var queue) ? queue.Count : 0;

    /// <summary>Takes the buffered invocations of a script, oldest first.</summary>
    public IReadOnlyList<Buffered> Take(Guid scriptId) =>
        _scripts.Remove(scriptId, out var queue) ? [.. queue] : [];

    /// <summary>A buffered invocation.</summary>
    internal sealed record Buffered(ScriptInvocation Invocation, TaskCompletionSource<ScriptInvocationResult> Done);
}
