using System.Diagnostics;
using Watchpoint.Health.Contracts;

namespace Watchpoint.Health.Internal.Sources;

/// <summary>This node's process resources (spec HLT §5 "Node resources"), from the runtime and the data volumes.</summary>
internal sealed class ProcessResourceSource(IReadOnlyList<string> volumes, TimeProvider time) : INodeResourceSource
{
    private readonly Lock _gate = new();
    private TimeSpan _lastCpu = Process.GetCurrentProcess().TotalProcessorTime;
    private long _lastAt = time.GetTimestamp();
    private TimeSpan _lastPause = GC.GetTotalPauseDuration();
    private int _lastCollections = GC.CollectionCount(0);

    public NodeResourceSample Sample()
    {
        using var process = Process.GetCurrentProcess();
        double cpu;
        double pause;
        lock (_gate)
        {
            var now = time.GetTimestamp();
            var elapsed = time.GetElapsedTime(_lastAt, now);
            var used = process.TotalProcessorTime - _lastCpu;
            cpu = elapsed > TimeSpan.Zero ? Math.Clamp(100 * used / (elapsed * Environment.ProcessorCount), 0, 100) : 0;

            // The runtime gives the total pause and counts, not a distribution: the mean pause of the interval stands in
            // for the p99, and the last GC's pause bounds it from below.
            var totalPause = GC.GetTotalPauseDuration();
            var collections = GC.CollectionCount(0);
            var mean = collections > _lastCollections ? (totalPause - _lastPause).TotalMilliseconds / (collections - _lastCollections) : 0;
            var last = GC.GetGCMemoryInfo().PauseDurations.ToArray().DefaultIfEmpty().Max().TotalMilliseconds;
            pause = Math.Max(mean, collections > _lastCollections ? last : 0);
            (_lastCpu, _lastAt, _lastPause, _lastCollections) = (process.TotalProcessorTime, now, totalPause, collections);
        }

        var memory = GC.GetGCMemoryInfo();
        return new NodeResourceSample(Math.Round(cpu, 1), process.WorkingSet64, memory.TotalAvailableMemoryBytes, Math.Round(pause, 1),
            ThreadPool.PendingWorkItemCount, [.. volumes.Select(Volume).OfType<VolumeSample>()], OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ? process.HandleCount : null);
    }

    private static VolumeSample? Volume(string path)
    {
        try
        {
            var drive = new DriveInfo(Path.GetFullPath(path));
            return drive.IsReady ? new VolumeSample(path, drive.AvailableFreeSpace, drive.TotalSize) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
