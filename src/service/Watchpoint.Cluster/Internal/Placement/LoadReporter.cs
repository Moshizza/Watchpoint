using System.Diagnostics;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Cluster.Internal.Placement;

/// <summary>
/// The load a node sends with its heartbeat (spec CLU §4, §9). CPU and rate are averages over about <see cref="Window"/>, so that a short peak moves nothing.
/// </summary>
internal sealed class LoadReporter
{
    /// <summary>How far back the averages look.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private readonly LeaseRenewer _renewer;
    private readonly IPlacementSource? _source;
    private readonly Func<IPipelineStatistics?> _pipeline;
    private readonly Func<TimeSpan> _cpuTime;
    private readonly int _processors;
    private readonly TimeProvider _time;
    private long _readAt;
    private TimeSpan _cpuBefore;
    private long? _observationsBefore;
    private double _cpu;
    private double _rate;

    /// <summary>Initializes a new instance of the <see cref="LoadReporter"/> class.</summary>
    /// <param name="renewer">What this node holds.</param>
    /// <param name="source">The devices of the connections.</param>
    /// <param name="pipeline">The pipeline, asked only once this node owns partitions: it depends on the ownership, so not before.</param>
    /// <param name="time">The clock.</param>
    /// <param name="cpuTime">The CPU time used so far; the process by default.</param>
    /// <param name="processors">The number of processors; those of the machine by default.</param>
    public LoadReporter(LeaseRenewer renewer, IPlacementSource? source, Func<IPipelineStatistics?> pipeline, TimeProvider time, Func<TimeSpan>? cpuTime = null, int? processors = null)
    {
        _renewer = renewer;
        _source = source;
        _pipeline = pipeline;
        _time = time;
        _cpuTime = cpuTime ?? (() => Environment.CpuUsage.TotalTime);
        _processors = processors ?? Environment.ProcessorCount;
        _readAt = time.GetTimestamp();
        _cpuBefore = _cpuTime();
    }

    /// <summary>Reads the load; called by the heartbeat only.</summary>
    /// <returns>The load.</returns>
    public NodeLoad Read()
    {
        int partitions = 0, connections = 0, devices = 0;
        foreach (var handle in _renewer.Held.Where(h => h.IsHeld))
        {
            if (handle.Key.TryGetPartition(out _))
            {
                partitions++;
            }
            else if (handle.Key.TryGetConnection(out var connection))
            {
                connections++;
                devices += _source?.Find(connection)?.Devices ?? 0;
            }
        }

        var pipeline = partitions > 0 ? _pipeline()?.Read() : null;
        var seconds = _time.GetElapsedTime(_readAt).TotalSeconds;
        if (seconds > 0)
        {
            var part = 1 - Math.Exp(-seconds / Window.TotalSeconds);
            var cpuNow = _cpuTime();
            _cpu += part * (Math.Clamp((cpuNow - _cpuBefore).TotalSeconds / seconds / _processors, 0, 1) - _cpu);
            _rate += part * ((pipeline is { } p && _observationsBefore is { } before ? Math.Max(0, p.Observations - before) / seconds : 0) - _rate);
            _cpuBefore = cpuNow;
            _observationsBefore = pipeline?.Observations;
            _readAt = _time.GetTimestamp();
        }

        using var process = Process.GetCurrentProcess();
        return new NodeLoad(Math.Round(_cpu, 3), process.WorkingSet64, partitions, connections, devices, Math.Round(_rate, 1)) { Backlog = pipeline?.Backlog ?? 0 };
    }
}
