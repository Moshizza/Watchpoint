namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>The evaluation state of one partition as stored in a snapshot (spec ALM §9, kind <c>alarm-eval</c>).</summary>
/// <param name="States">The delay state of each (rule, source).</param>
/// <param name="Counts">The occurrences inside each count window.</param>
/// <param name="Sequences">The progress of each sequence.</param>
/// <param name="Open">The (rule, source) pairs with an open event alarm.</param>
internal sealed record EvaluationSnapshot(IReadOnlyList<StateSnapshot> States, IReadOnlyList<CountSnapshot> Counts, IReadOnlyList<SequenceSnapshot> Sequences, IReadOnlyList<KeySnapshot> Open);

/// <summary>A delay state.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Device">The source.</param>
/// <param name="Phase">The phase number.</param>
/// <param name="Since">Since when.</param>
/// <param name="Cause">What raised it.</param>
internal sealed record StateSnapshot(Guid Rule, Guid? Device, int Phase, DateTimeOffset Since, string Cause);

/// <summary>A count window.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Device">The source.</param>
/// <param name="Times">The occurrences.</param>
internal sealed record CountSnapshot(Guid Rule, Guid? Device, IReadOnlyList<DateTimeOffset> Times);

/// <summary>A sequence in progress.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Device">The source.</param>
/// <param name="Position">The step reached.</param>
/// <param name="StartedAt">When the first step matched.</param>
/// <param name="Source">The device of the first step.</param>
internal sealed record SequenceSnapshot(Guid Rule, Guid? Device, int Position, DateTimeOffset StartedAt, Guid? Source);

/// <summary>A (rule, source) pair.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Device">The source.</param>
internal sealed record KeySnapshot(Guid Rule, Guid? Device);
