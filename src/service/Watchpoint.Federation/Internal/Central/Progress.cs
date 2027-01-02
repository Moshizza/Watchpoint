using System.Collections.Immutable;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Central;

/// <summary>
/// Where a session of a central is (spec FED §5). It never changes: what was not stored leaves the one before, and is done again from there.
/// </summary>
/// <param name="First">Every set of this session has a higher number, and every set of an older session a lower one.</param>
/// <param name="Last">The number of the newest set.</param>
/// <param name="Sets">The number of the newest set of each kind on each way.</param>
/// <param name="Running">The sets that have begun and not ended.</param>
/// <param name="Past">The place up to which a log tells the past: where it ended when it began to send. None once it is there.</param>
internal sealed record Progress(long First, long Last, ImmutableDictionary<(string Way, string Kind), long> Sets, ImmutableHashSet<(string Way, string Kind)> Running,
    ImmutableDictionary<string, ulong> Past)
{
    private const long PerSession = 1_000_000;

    public static Progress Of(long session) => new(session * PerSession, session * PerSession, ImmutableDictionary<(string, string), long>.Empty, [], ImmutableDictionary<string, ulong>.Empty);

    /// <summary>The set that an item belongs to: also one that comes after the set has ended is there, and is not older than it.</summary>
    public long SetOf(string way, string kind) => Sets.GetValueOrDefault((way, kind), First);

    public Progress Begin(string way, string kind) => this with { Last = Last + 1, Sets = Sets.SetItem((way, kind), Last + 1), Running = Running.Add((way, kind)) };

    /// <summary>A set has ended; what has a lower number than it is not there any more.</summary>
    public (Progress Next, long? Set) End(string way, string kind) => Running.Contains((way, kind)) ? (this with { Running = Running.Remove((way, kind)) }, Sets[(way, kind)]) : (this, null);

    /// <summary>A batch of a log has come: whether it still tells the past.</summary>
    public (Progress Next, bool Past) Come(Batch batch)
    {
        var way = batch.Upto.Log;
        var end = Past.TryGetValue(way, out var known) ? known : batch.End;
        return batch.Upto.Position_ >= end ? (this with { Past = Past.SetItem(way, 0) }, false) : (this with { Past = Past.SetItem(way, end) }, true);
    }

    /// <summary>A log begins anew within the session, such as after another filter was chosen: it can have a past again.</summary>
    public Progress Anew(Batch batch) => this with { Past = Past.Remove(batch.Upto.Log) };
}
