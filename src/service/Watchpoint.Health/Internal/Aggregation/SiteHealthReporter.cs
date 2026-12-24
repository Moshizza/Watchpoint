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
/// Raises the system events of the site-wide and the roaming items once per site (spec HLT §6). Every node measures the
/// site-wide items and sends the statuses of the roaming items it has; the node
/// that holds the singleton lease <see cref="LeaseName"/> reports them. It sends what it reported with its snapshots
/// (<see cref="SiteHealthReport"/>), the events it is about to publish included, so that the node that takes over:
/// <list type="bullet">
/// <item>does not repeat what was reported;</item>
/// <item>publishes again, with the same record ids, the events that may not have reached the log (which stores an id once);</item>
/// <item>reports the changes it saw itself since the last snapshot of the former node.</item>
/// </list>
/// <see cref="Update"/> and <see cref="Publish"/> are called by one snapshot at a time; the events leave beside the health
/// loop (<see cref="EventPass"/>).
/// </summary>
internal sealed class SiteHealthReporter : IDisposable
{
    /// <summary>The singleton lease of the reporting node.</summary>
    public const string LeaseName = "site-health";

    /// <summary>How long a node that knows no report listens for one before it starts its own (a snapshot is sent every 10 s).</summary>
    public static readonly TimeSpan ListenFor = TimeSpan.FromSeconds(15);

    /// <summary>How long no node may list a roaming item before its fault is over: its work was switched off, not moved.</summary>
    public static readonly TimeSpan GoneAfter = TimeSpan.FromMinutes(2);

    /// <summary>How long a worse status of a roaming item must last while a member is silent: that node may have the item.</summary>
    public static readonly TimeSpan WorseFor = TimeSpan.FromSeconds(15);

    private readonly HealthNode _self;
    private readonly ILeaseGate _gate;
    private readonly Func<IReadOnlyList<HealthNode>> _members;
    private readonly ThresholdEvaluator _evaluator;
    private readonly HealthEventPublisher _publisher;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly IDisposable _subscription;
    private readonly Lock _heardGate = new();
    private readonly List<HealthTransition> _unreported = [];
    private readonly Dictionary<Guid, NodeHealthSnapshot> _nodes = [];
    private readonly Dictionary<string, DateTimeOffset> _unlistedSince = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Item, string Metric), DateTimeOffset> _worseSince = [];
    private SiteHealthReport? _heard;
    private SiteHealthReport? _report;
    private readonly Lock _reportGate = new();
    private readonly EventPass _pass;
    private HashSet<Guid> _sent = [];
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
        _self = self;
        _gate = gate;
        _members = members;
        _evaluator = evaluator;
        _publisher = new HealthEventPublisher(events, logger);
        _time = time;
        _logger = logger;
        _pass = new EventPass(DrainAsync, logger);
        _subscription = channel.Subscribe(snapshot =>
        {
            if (snapshot.Node.Id != self.Id)
            {
                Hear(snapshot);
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

    /// <summary>Takes the site-wide and the roaming items of a snapshot into account, before the snapshot is sent.</summary>
    /// <param name="items">The ids of the site-wide items this node measured.</param>
    /// <param name="transitions">Their transitions on this node.</param>
    /// <param name="roaming">The statuses of the roaming items on this node.</param>
    /// <param name="at">The snapshot time.</param>
    /// <returns>The report to send with the snapshot, or null while none is known.</returns>
    public SiteHealthReport? Update(IReadOnlySet<string> items, IReadOnlyList<HealthTransition> transitions, IReadOnlyList<RoamingHealthLevel> roaming, DateTimeOffset at)
    {
        lock (_reportGate)
        {
            return UpdateReport(items, transitions, roaming, at);
        }
    }

    private SiteHealthReport? UpdateReport(IReadOnlySet<string> items, IReadOnlyList<HealthTransition> transitions, IReadOnlyList<RoamingHealthLevel> roaming, DateTimeOffset at)
    {
        _listeningSince ??= at;
        var lease = Volatile.Read(ref _lease) is { Lost.IsCancellationRequested: false } held ? held : null;
        if (lease is not null && ReferenceEquals(lease, _reportingUnder))
        {
            return Report(items, roaming, at);
        }

        // Another lease than before counts as a takeover too: another node may have reported in between.
        if (_reportingUnder is not null)
        {
            _reportingUnder = null;
            _unlistedSince.Clear();
            _worseSince.Clear();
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

        return Report(items, roaming, at);
    }

    /// <summary>
    /// Publishes the waiting events while this node reports; called once the snapshot with the report was sent. Only the
    /// events of a snapshot that has left are published: the node that takes over knows each of them.
    /// </summary>
    public void Publish()
    {
        lock (_reportGate)
        {
            if (_reportingUnder is null || _report is null)
            {
                return;
            }

            _sent = [.. _report.Pending.Select(e => e.Id)];
        }

        _pass.Start();
    }

    /// <summary>Publishes what is left while the node stops; what stays is in the report, which the other nodes have.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes once published or given up.</returns>
    public async Task StopAsync(CancellationToken ct)
    {
        await _pass.StopAsync(_time, ct).ConfigureAwait(false);
        lock (_reportGate)
        {
            if (_reportingUnder is not null && _report is { Pending.Count: > 0 } report)
            {
                HealthLog.EventsNotPublished(_logger, report.Pending.Count);
            }
        }
    }

    public void Dispose()
    {
        _subscription.Dispose();
        _pass.Dispose();
    }

    private async Task<bool> DrainAsync(CancellationToken ct)
    {
        while (true)
        {
            Lease lease;
            SiteHealthEvent next;
            int waiting;
            lock (_reportGate)
            {
                if (_reportingUnder is not { Lost.IsCancellationRequested: false } held || _report is not { Pending: [var first, ..] } report || !_sent.Contains(first.Id))
                {
                    return true;
                }

                (lease, next, waiting) = (held, first, report.Pending.Count);
            }

            // A lost lease stops the send: the event stays in the report, which the next reporting node has.
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
            try
            {
                var transition = new HealthTransition(next.ItemId, next.Metric, next.Value, next.From, next.To, next.Threshold, next.Unit, next.At);
                if (!await _publisher.TryPublishAsync(transition, next.Id, waiting, either.Token).ConfigureAwait(false))
                {
                    return false;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return true;
            }

            lock (_reportGate)
            {
                _report = _report! with { Pending = [.. _report.Pending.Where(e => e.Id != next.Id)] };
            }
        }
    }

    private void Hear(NodeHealthSnapshot snapshot)
    {
        lock (_heardGate)
        {
            if (!_nodes.TryGetValue(snapshot.Node.Id, out var last) || snapshot.At >= last.At)
            {
                _nodes[snapshot.Node.Id] = snapshot;
            }

            if (snapshot.SiteReport is not { } report)
            {
                return;
            }

            if (_heard is null || report.Revision > _heard.Revision)
            {
                _heard = report;
            }
        }
    }

    private SiteHealthReport Report(IReadOnlySet<string> items, IReadOnlyList<RoamingHealthLevel> roaming, DateTimeOffset at)
    {
        foreach (var level in _evaluator.Levels(items, at))
        {
            Add(level, at);
        }

        ReportRoaming(roaming, at);
        return _report = _report! with { Revision = _report.Revision + 1, At = at };
    }

    /// <summary>
    /// Compares the roaming items of all nodes with what was reported. While an item moves, two nodes can list it: the best
    /// status counts. An item without a decided status, or on no node, keeps the reported one, unless it is gone.
    /// </summary>
    private void ReportRoaming(IReadOnlyList<RoamingHealthLevel> own, DateTimeOffset at)
    {
        List<NodeHealthSnapshot> fresh;
        lock (_heardGate)
        {
            foreach (var old in _nodes.Where(n => at - n.Value.At > ClusterHealthAggregator.StaleAfter).Select(n => n.Key).ToList())
            {
                _nodes.Remove(old);
            }

            fresh = [.. _nodes.Values.Where(n => n.Roaming is not null)];
        }

        // A node that is not heard may have the item: nothing gets worse at once, and nothing is gone.
        var all = _members().All(m => m.Id == _self.Id || fresh.Exists(n => n.Node.Id == m.Id));
        List<RoamingHealthLevel> listed = [.. own, .. fresh.SelectMany(n => n.Roaming!)];
        foreach (var levels in listed.Where(l => l.Status != HealthStatus.Unknown).GroupBy(l => (l.ItemId, l.Metric)).OrderBy(g => g.Key.ItemId, StringComparer.Ordinal))
        {
            var best = levels.MinBy(l => l.Status.Rank())!;
            var reported = _report!.Levels.FirstOrDefault(l => l.ItemId == best.ItemId && l.Metric == best.Metric)?.Status ?? HealthStatus.Ok;
            if (all || best.Status.Rank() <= reported.Rank())
            {
                _worseSince.Remove(levels.Key);
            }
            else
            {
                _worseSince.TryAdd(levels.Key, at);
                if (at - _worseSince[levels.Key] < WorseFor)
                {
                    continue;
                }
            }

            Add(new HealthLevel(best.ItemId, best.Metric, best.Status, best.Value, best.Threshold, best.Unit), at, roaming: true);
        }

        var present = listed.Select(l => l.ItemId).ToHashSet(StringComparer.Ordinal);
        var unlisted = all
            ? _report!.Levels.Where(l => l.Roaming && l.Status != HealthStatus.Ok && !present.Contains(l.ItemId)).ToList()
            : [];
        foreach (var back in _unlistedSince.Keys.Except(unlisted.Select(l => l.ItemId), StringComparer.Ordinal).ToList())
        {
            _unlistedSince.Remove(back);
        }

        foreach (var level in unlisted)
        {
            _unlistedSince.TryAdd(level.ItemId, at);
            if (at - _unlistedSince[level.ItemId] >= GoneAfter)
            {
                Add(new HealthLevel(level.ItemId, level.Metric, HealthStatus.Ok, 0, null, null), at, roaming: true);
            }
        }
    }

    /// <summary>Adds the event of a status that differs from the reported one.</summary>
    private void Add(HealthLevel level, DateTimeOffset at, bool roaming = false)
    {
        var report = _report!;
        var last = report.Levels.FirstOrDefault(l => l.ItemId == level.ItemId && l.Metric == level.Metric)
            ?? new SiteHealthLevel(level.ItemId, level.Metric, HealthStatus.Ok, 0, roaming);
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
