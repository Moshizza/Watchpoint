namespace Watchpoint.Pipeline.Contracts;

/// <summary>The ingest pipeline of this node, from counters it keeps in memory (spec HLT §5).</summary>
/// <param name="Observations">Observations settled since the node started, whatever their outcome.</param>
/// <param name="Coalesced">Observations coalesced since the node started.</param>
/// <param name="LatencyP95Ms">
/// The 95th percentile time from reception until the subscribers were done, over the observations of the last minute, in
/// milliseconds; 0 when there were none.
/// </param>
/// <param name="Backlog">Observations waiting in the most loaded partition.</param>
/// <param name="SideEffectQueues">The depth of each side-effect queue.</param>
public sealed record PipelineStatistics(long Observations, long Coalesced, double LatencyP95Ms, long Backlog,
    IReadOnlyDictionary<string, long> SideEffectQueues);

/// <summary>Read-only statistics of the pipeline of this node.</summary>
public interface IPipelineStatistics
{
    /// <summary>Reads the counters; no I/O.</summary>
    /// <returns>The statistics.</returns>
    PipelineStatistics Read();
}
