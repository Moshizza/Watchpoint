namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>A timeline event of a <see cref="ProcessSupervisor"/>.</summary>
/// <param name="state">The state after the event.</param>
/// <param name="timelineEvent">The event.</param>
/// <param name="generation">The generation it belongs to.</param>
public sealed class SupervisorEventArgs(HostState state, HostTimelineEvent timelineEvent, int generation) : EventArgs
{
    /// <summary>Gets the state after the event.</summary>
    public HostState State { get; } = state;

    /// <summary>Gets the event.</summary>
    public HostTimelineEvent Event { get; } = timelineEvent;

    /// <summary>Gets the generation the event belongs to.</summary>
    public int Generation { get; } = generation;
}
