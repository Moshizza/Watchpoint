using Watchpoint.Health.Contracts;
using static Watchpoint.Health.Internal.Thresholds.HealthMetrics;

namespace Watchpoint.Health.Internal.Collectors;

/// <summary>
/// Node resources (HLT §5): CPU, memory, GC pauses, thread pool, disk free per data volume, handles; and the work the node
/// carries (devices, connections, partitions, sessions) for the capacity advisor.
/// </summary>
internal sealed class NodeResourcesCollector(HealthNode node, INodeResourceSource? source, INodeLoadSource? load = null) : IHealthCollector
{
    private const decimal Gb = 1024m * 1024m * 1024m;

    public string Name => "NodeResources";

    public string Category => HealthCategories.Node;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var s = source.Sample();
        var prefix = $"node.{node.Id:N}";
        var memory = s.MemoryLimitBytes > 0 ? Math.Round(100m * s.WorkingSetBytes / s.MemoryLimitBytes, 1) : 0m;
        var readings = new List<HealthReading>
        {
            new($"{prefix}.cpu", Category, Texts.Item("cpu", ("node", node.Name)), [new MetricReading(NodeCpu, Math.Round((decimal)s.CpuPercent, 1), "%")]),
            new($"{prefix}.memory", Category, Texts.Item("memory", ("node", node.Name)),
                [new MetricReading(NodeMemory, memory, "%"), new MetricReading(NodeMemoryBytes, s.WorkingSetBytes, "B")]),
            new($"{prefix}.runtime", Category, Texts.Item("runtime", ("node", node.Name)),
            [
                new MetricReading(NodeGcPauseP99, Math.Round((decimal)s.GcPauseP99Ms, 1), "ms"),
                new MetricReading(NodeThreadPoolQueue, s.ThreadPoolQueue, null),
                .. s.Handles is { } h ? [new MetricReading(NodeHandles, h, null)] : Array.Empty<MetricReading>(),
            ]),
        };
        if (load?.Sample() is { } l)
        {
            readings.Add(new($"{prefix}.load", Category, Texts.Item("load", ("node", node.Name)),
            [
                new MetricReading(NodeDevices, l.Devices, null),
                new MetricReading(NodeConnections, l.Connections, null),
                new MetricReading(NodePartitions, l.Partitions, null),
                new MetricReading(NodeWebSessions, l.WebSessions, null),
            ]));
        }

        foreach (var volume in s.Volumes)
        {
            var free = volume.TotalBytes > 0 ? Math.Round(100m * volume.FreeBytes / volume.TotalBytes, 1) : 0m;
            readings.Add(new($"{prefix}.disk.{volume.Path}", Category, Texts.Item("disk", ("node", node.Name), ("volume", volume.Path)),
                [new MetricReading(NodeDiskFree, free, "%"), new MetricReading(NodeDiskFreeGb, Math.Round(volume.FreeBytes / Gb, 1), "GB")]));
        }

        return ValueTask.FromResult<IReadOnlyList<HealthReading>>(readings);
    }
}

/// <summary>Clock (HLT §5): the largest offset against cluster peers and time peers.</summary>
internal sealed class ClockCollector(HealthNode node, IClockOffsetSource? source) : IHealthCollector
{
    public string Name => "Clock";

    public string Category => HealthCategories.Node;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        var offsets = source is null ? [] : await source.OffsetsAsync(ct).ConfigureAwait(false);
        if (offsets.Count == 0)
        {
            return [];
        }

        var worst = offsets.MaxBy(o => Math.Abs(o.OffsetSeconds))!;
        return
        [
            new($"node.{node.Id:N}.clock", Category, Texts.Item("clock", ("node", node.Name)),
                [new MetricReading(ClockOffset, Math.Round((decimal)Math.Abs(worst.OffsetSeconds), 3), "s")],
                Message: Texts.Says("clockPeer", ("peer", worst.Peer), ("offset", worst.OffsetSeconds))),
        ];
    }
}

/// <summary>System clock (HLT §5): whether the clock of this node was changed by more than a usual correction, also without any peer.</summary>
internal sealed class SystemClockCollector(HealthNode node, ISystemClockSource? source) : IHealthCollector
{
    public string Name => "SystemClock";

    public string Category => HealthCategories.Node;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var wrong = source.Sample();
        return ValueTask.FromResult<IReadOnlyList<HealthReading>>(
        [
            new($"node.{node.Id:N}.systemClock", Category, Texts.Item("systemClock", ("node", node.Name)), [], wrong is null ? HealthStatus.Ok : HealthStatus.Warning,
                wrong is null ? null : Texts.Says(wrong.Clock < wrong.Expected ? "clockBehind" : "clockAhead", ("clock", wrong.Clock), ("expected", wrong.Expected))),
        ]);
    }
}

/// <summary>Licence count (HLT §5): whether this node counts other licensed devices than the database has.</summary>
internal sealed class LicenceCountCollector(HealthNode node, ILicenceCountSource? source) : IHealthCollector
{
    public string Name => "LicenceCount";

    public string Category => HealthCategories.Licence;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var differ = source.Sample();
        return ValueTask.FromResult<IReadOnlyList<HealthReading>>(
        [
            new($"node.{node.Id:N}.licenceCount", Category, Texts.Item("licenceCount", ("node", node.Name)), [], differ is null ? HealthStatus.Ok : HealthStatus.Warning,
                differ is null ? null : Texts.Says("licenceCountsDiffer", ("here", differ.Here), ("stored", differ.Stored))),
        ]);
    }
}
