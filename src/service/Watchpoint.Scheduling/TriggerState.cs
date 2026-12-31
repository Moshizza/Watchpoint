using System.Collections.Concurrent;

namespace Watchpoint.Scheduling;

/// <summary>What is stored of a trigger (spec SCH §6 <c>wp_scheduling.trigger_state</c>).</summary>
/// <param name="HandledUpTo">Up to when it was handled: planned times after it were missed while no node fired it.</param>
/// <param name="Fired">The planned times that fired and are handled.</param>
/// <param name="Definition">What the times are planned by (the expression, the version of the calendar): the ranges hold for it alone. Empty in a row from before it was kept: they hold for the next one that comes.</param>
public sealed record TriggerState(DateTimeOffset HandledUpTo, IReadOnlyList<FiredRange> Fired, string Definition)
{
    /// <summary>The fired times as they count for a definition.</summary>
    internal FiredTimes FiredFor(string definition) => Definition == definition || Definition.Length == 0 ? new FiredTimes(Fired) : new FiredTimes(Fired).Ends();

    /// <summary>What is stored after another state: that one's times stay.</summary>
    internal TriggerState After(TriggerState old) => this with { Fired = old.FiredFor(Definition).With(Fired, HandledUpTo).Ranges };
}

/// <summary>Keeps the state of the triggers over restarts and changes of the node that fires them (spec SCH §5, §6).</summary>
public interface ITriggerStateStore
{
    /// <summary>Gets the state of a trigger.</summary>
    /// <param name="owner">The owner.</param>
    /// <param name="key">The key.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The state, or <see langword="null"/> when nothing is stored.</returns>
    ValueTask<TriggerState?> GetAsync(string owner, string key, CancellationToken ct);

    /// <summary>
    /// Stores the state of a trigger, only after its callback ended. The fired times are added to those that are there: another node may have written since.
    /// </summary>
    /// <param name="owner">The owner.</param>
    /// <param name="key">The key.</param>
    /// <param name="state">The state.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    ValueTask SetAsync(string owner, string key, TriggerState state, CancellationToken ct);
}

/// <summary>Keeps the state in memory.</summary>
public sealed class InMemoryTriggerStateStore : ITriggerStateStore
{
    private readonly ConcurrentDictionary<(string, string), TriggerState> _state = new();

    /// <inheritdoc/>
    public ValueTask<TriggerState?> GetAsync(string owner, string key, CancellationToken ct) => ValueTask.FromResult(_state.GetValueOrDefault((owner, key)));

    /// <inheritdoc/>
    public ValueTask SetAsync(string owner, string key, TriggerState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        _state.AddOrUpdate((owner, key), state, (_, old) => state.After(old));
        return ValueTask.CompletedTask;
    }
}
