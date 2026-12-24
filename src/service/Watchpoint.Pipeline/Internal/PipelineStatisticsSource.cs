using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Partitions;
using Watchpoint.Pipeline.Internal.SideEffects;

namespace Watchpoint.Pipeline.Internal;

/// <summary>The statistics of the pipeline of this node (spec HLT §5), read from memory.</summary>
internal sealed class PipelineStatisticsSource(PipelineMetrics metrics, PartitionRouter router, SideEffectQueue sideEffects) : IPipelineStatistics
{
    public PipelineStatistics Read() => new(metrics.ObservationCount, metrics.CoalescedCount, metrics.RecentLatencyP95Ms(), router.MaxQueued,
        sideEffects.GetStats().Classes.ToDictionary(c => SideEffectName(c.Key), c => (long)c.Value.Queued, StringComparer.Ordinal));

    private static string SideEffectName(SideEffectClass value)
    {
        var name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }
}
