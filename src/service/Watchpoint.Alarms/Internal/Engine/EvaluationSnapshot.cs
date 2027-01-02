namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>The evaluation state of one partition as stored in a snapshot (spec ALM §9, kind <c>alarm-eval</c>).</summary>
/// <param name="States">The delay state of each (rule, source).</param>
/// <param name="Counts">The occurrences inside each count window.</param>
/// <param name="Sequences">The progress of each sequence.</param>
/// <param name="Open">The (rule, source) pairs with an open event alarm.</param>
/// <param name="Pending">The event alarms waiting for their start delay.</param>
/// <param name="Watch">The (rule, device) pairs of time-dependent rules re-evaluated on ticks.</param>
/// <param name="SystemStream">Which <c>WP_SYS</c> stream <c>System</c> belongs to.</param>
/// <param name="System">The sequence of the last <c>WP_SYS</c> record applied to the partition (system rules).</param>
/// <param name="Answered">What automations asked for before and the open alarms do not tell.</param>
/// <param name="AnsweredSince">From when on nothing is missing there; <see langword="null"/>: an earlier version stored it, which did not know.</param>
/// <param name="Looked">The installed rules that looked at every device of the partition (ALM §4.4). What is missing is still owed.</param>
internal sealed record EvaluationSnapshot(IReadOnlyList<StateSnapshot> States, IReadOnlyList<CountSnapshot> Counts, IReadOnlyList<SequenceSnapshot> Sequences, IReadOnlyList<KeySnapshot> Open,
    IReadOnlyList<PendingSnapshot>? Pending = null, IReadOnlyList<KeySnapshot>? Watch = null, long System = 0, long? SystemStream = null,
    IReadOnlyList<Lifecycle.AnsweredRaise>? Answered = null, DateTimeOffset? AnsweredSince = null,
    IReadOnlyList<Guid>? Looked = null);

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

/// <summary>An event alarm waiting for its start delay (ALM §10).</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Device">The source.</param>
/// <param name="Since">When the event happened.</param>
/// <param name="Priority">The priority of the raise.</param>
/// <param name="Cause">The cause.</param>
/// <param name="Immediate">Whether the alarm resolves right after it is raised.</param>
/// <param name="TitleArgs">The title arguments from the event.</param>
internal sealed record PendingSnapshot(Guid Rule, Guid? Device, DateTimeOffset Since, int Priority, string Cause, bool Immediate,
    IReadOnlyDictionary<string, string>? TitleArgs = null);
