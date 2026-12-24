using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Health.Internal.Aggregation;

/// <summary>
/// Raises the system events of the site-wide items once per site (spec HLT §6). Every node measures these items; the node
/// that holds the singleton lease <see cref="LeaseName"/> reports them. It sends what it reported with its snapshots
/// (<see cref="SiteHealthReport"/>), the events it is about to publish included, so that the node that takes over:
/// <list type="bullet">
/// <item>does not repeat what was reported;</item>
/// <item>publishes again, with the same record ids, the events that may not have reached the log (which stores an id once);</item>
/// <item>reports the changes it saw itself since the last snapshot of the former node.</item>
/// </list>
/// <see cref="Update"/> and <see cref="PublishAsync"/> are called by one snapshot at a time.
/// </summary>
internal sealed class SiteHealthReporter : IDisposable
{
    /// <summary>The singleton lease of the reporting node.</summary>
    public const string LeaseName = "site-health";

    /// <summary>How long a node that knows no report listens for one before it starts its own (a snapshot is sent every 10 s).</summary>
    public static readonly TimeSpan ListenFor = TimeSpan.FromSeconds(15);

    private readonly ILeaseGate _gate;
    private readonly Func<IReadOnlyList<HealthNode>> _members;
    private readonly ThresholdEvaluator _evaluator;
    private readonly HealthEventPublisher _publisher;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly IDisposable _subscription;
    private readonly Lock _heardGate = new();
    private readonly List<HealthTransition> _unreported = [];
    private SiteHealthReport? _heard;
    private SiteHealthReport? _report;
    private DateTimeOffset? _listeningSince;
    private Lease? _lease;
    private Lease? _reportingUnder;

    /// <summary>Creates the reporter, subscribed to the other nodes' snapshots.</summary>
    /// <param name="self">This node.</param>
    /// <param name="gate">The lease gate of the cluster.</param>
    /// <param name="channel">The snapshot channel.</param>
    /// <param name="members">The current cluster members.</param>
    /// <param name="evaluator">The evaluator of this node's snapshots.</param>
    /// <param name="events">The system event publisher.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public SiteHealthReporter(HealthNode self, ILeaseGate gate, IHealthSnapshotChannel channel, Func<IReadOnlyList<HealthNode>> members,
        ThresholdEvaluator evaluator, ISystemEventPublisher events, TimeProvider time, ILogger<SiteHealthReporter> logger)
    {
        _gate = gate;
        _members = members;
        _evaluator = evaluator;
        _publisher = new HealthEventPublisher(events, logger);
        _time = time;
        _logger = logger;
        _subscription = channel.Subscribe(snapshot =>
        {
            if (snapshot.Node.Id != self.Id && snapshot.SiteReport is { } report)
            {
                Hear(report);
            }
        });
    }

    /// <summary>Gets a value indicating whether this node holds the lease; it reports from its next snapshot.</summary>
    public bool HoldsLease => Volatile.Read(ref _lease) is { Lost.IsCancellationRequested: false };

    /// <summary>Holds the lease whenever it is free, until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that ends at the cancellation.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var lost = await _gate.WaitUntilHeldAsync(LeaseName, ct).ConfigureAwait(false);
                Volatile.Write(ref _lease, new Lease(lost));
                using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lost);
                await Task.Delay(Timeout.InfiniteTimeSpan, _time, either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The node stops, or the lease is lost: wait for it again.
            }
            catch (Exception e)
            {
                HealthLog.LoopFailed(_logger, e);
                await Task.Delay(NodeHealthMonitor.Interval, _time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                Volatile.Write(ref _lease, null);
            }
        }
    }

    /// <summary>Takes the site-wide items of a snapshot into account, before the snapshot is sent.</summary>
    /// <param name="items">The ids of the site-wide items this node measured.</param>
    /// <param name="transitions">Their transitions on this node.</param>
    /// <param name="at">The snapshot time.</param>
    /// <returns>The report to send with the snapshot, or null while none is known.</returns>
    public SiteHealthReport? Update(IReadOnlySet<string> items, IReadOnlyList<HealthTransition> transitions, DateTimeOffset at)
    {
        _listeningSince ??= at;
        var lease = Volatile.Read(ref _lease) is { Lost.IsCancellationRequested: false } held ? held : null;
        if (lease is not null && ReferenceEquals(lease, _reportingUnder))
        {
            return Report(items, at);
        }

        // Another lease than before counts as a takeover too: another node may have reported in between.
        if (_reportingUnder is not null)
        {
            _reportingUnder = null;
            HealthLog.SiteReportStopped(_logger);
        }

        lock (_heardGate)
        {
            if (_heard is { } heard && (_report is null || heard.Revision > _report.Revision))
            {
                _report = heard;
            }
        }

        _unreported.AddRange(transitions);
        _unreported.RemoveAll(t => t.At <= _report?.At);
        if (_unreported.Count > SystemEventTransitionSink.MaxPending)
        {
            _unreported.RemoveRange(0, _unreported.Count - SystemEventTransitionSink.MaxPending);
        }

        if (lease is null || (_report is null && at - _listeningSince < ListenFor && _members().Count > 1))
        {
            return _report;
        }

        // This node takes over: first what it saw since the last report, then the statuses as they are now.
        _reportingUnder = lease;
        HealthLog.SiteReportStarted(_logger);
        _report ??= new SiteHealthReport(Guid.CreateVersion7(), 0, at, [], []);
        foreach (var t in _unreported)
        {
            Add(new HealthLevel(t.ItemId, t.Metric, t.To, t.Value, t.Threshold, t.Unit), t.At);
        }

        _unreported.Clear();
        foreach (var level in _report.Levels)
        {
            _evaluator.Adopt(level.ItemId, level.Metric, level.Status);
        }

        return Report(items, at);
    }

    /// <summary>Publishes the waiting events while this node reports; called once the snapshot with the report was sent.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes once they are published or the event log is unavailable.</returns>
    public async ValueTask PublishAsync(CancellationToken ct)
    {
        if (_reportingUnder is not { } lease)
        {
            return;
        }

        using var held = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        try
        {
            while (_report is { Pending: [var next, ..] } report)
            {
                held.Token.ThrowIfCancellationRequested();
                var transition = new HealthTransition(next.ItemId, next.Metric, next.Value, next.From, next.To, next.Threshold, next.Unit, next.At);
                if (!await _publisher.TryPublishAsync(transition, next.Id, report.Pending.Count, held.Token).ConfigureAwait(false))
                {
                    return;
                }

                _report = report with { Pending = [.. report.Pending.Skip(1)] };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The lease is lost: the events stay in the report, which the next reporting node has.
        }
    }

    public void Dispose() => _subscription.Dispose();

    private void Hear(SiteHealthReport report)
    {
        lock (_heardGate)
        {
            if (_heard is null || report.Revision > _heard.Revision)
            {
                _heard = report;
            }
        }
    }

    private SiteHealthReport Report(IReadOnlySet<string> items, DateTimeOffset at)
    {
        foreach (var level in _evaluator.Levels(items, at))
        {
            Add(level, at);
        }

        return _report = _report! with { Revision = _report.Revision + 1, At = at };
    }

    /// <summary>Adds the event of a status that differs from the reported one.</summary>
    private void Add(HealthLevel level, DateTimeOffset at)
    {
        var report = _report!;
        var last = report.Levels.FirstOrDefault(l => l.ItemId == level.ItemId && l.Metric == level.Metric)
            ?? new SiteHealthLevel(level.ItemId, level.Metric, HealthStatus.Ok, 0);
        if (last.Status == level.Status)
        {
            return;
        }

        var next = last with { Status = level.Status, Events = last.Events + 1 };
        var raised = new SiteHealthEvent(IdOf(report.Chain, next), level.ItemId, level.Metric, level.Value, last.Status, level.Status, level.Threshold, level.Unit, at);
        IReadOnlyList<SiteHealthEvent> pending = [.. report.Pending, raised];
        if (pending.Count > SystemEventTransitionSink.MaxPending)
        {
            var dropped = pending[0];
            HealthLog.EventFailed(_logger, new HealthTransition(dropped.ItemId, dropped.Metric, 0, dropped.From, dropped.To, null, null, dropped.At).EventKind, dropped.ItemId, null);
            pending = [.. pending.Skip(1)];
        }

        _report = report with { Levels = [.. report.Levels.Where(l => l != last), next], Pending = pending };
    }

    /// <summary>The same event has the same id on every node of the chain.</summary>
    private static Guid IdOf(Guid chain, SiteHealthLevel level)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"{chain:N}|{level.Events}|{level.Status}|{level.Metric}|{level.ItemId}");
        var id = SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 16);
        id[6] = (byte)((id[6] & 0x0F) | 0x80);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return new Guid(id, bigEndian: true);
    }

    private sealed record Lease(CancellationToken Lost);
}
