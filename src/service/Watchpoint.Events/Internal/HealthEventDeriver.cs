using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Events.Internal;

/// <summary>Tells whether the server hosting a device is offline or unknown (spec EVT §5).</summary>
internal interface IServerAvailability
{
    /// <summary>Returns whether the hosting server of a device is unavailable.</summary>
    /// <param name="entity">The device; a server is never away because of another one.</param>
    /// <returns><see langword="true"/> when its health is caused by its server; <see langword="null"/> when there is no such device or server any more.</returns>
    bool? IsServerUnavailable(Guid entity);
}

/// <summary>
/// Derives <c>health.*</c> events from <c>health</c> records (spec EVT §5), a partition subscriber at order 150 (after state and
/// before alarms). Derived record ids are deterministic so a replay never duplicates them. What was before is remembered per partition:
/// the workers of all partitions call this one instance at once. It is the state after a recovery, so a restart or another node is no change.
/// Who was told that a device went offline is told that it came back, and nobody else: a device that goes and returns with its server is no event.
/// </summary>
internal sealed class HealthEventDeriver(ILogRecordTypeRegistry registry, IServerAvailability servers, IPartitionStates states, EventsMetrics? metrics = null)
    : IPartitionSubscriber
{
    public const string WentOffline = "health.wentOffline";
    public const string CameOnline = "health.cameOnline";
    public const string FaultRaised = "health.faultRaised";
    public const string FaultCleared = "health.faultCleared";

    /// <summary>How long the devices of a server that is back have to return, before what is different from before is told.</summary>
    internal static readonly TimeSpan ReturnTime = TimeSpan.FromMinutes(1);

    private static readonly EventPath _wentOffline = EventPath.FromTrusted(WentOffline);
    private static readonly EventPath _cameOnline = EventPath.FromTrusted(CameOnline);

    private readonly Dictionary<Guid, Known>[] _known = [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(_ => new Dictionary<Guid, Known>())];

    /// <summary>Per partition: who is looked at on every tick, because the events do not say yet what the health says, or may not have to.</summary>
    private readonly HashSet<Guid>[] _open = [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(_ => new HashSet<Guid>())];

    public int Order => 150;

    public string Name => "events.health";

    public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(context);
        Process(context.Partition, records, context.Emit);
    }

    public void OnTick(PartitionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Tick(context.Partition, context.Now, context.Emit);
    }

    /// <summary>
    /// The state module (order 100) is complete: what it holds is what was before the next record (spec PIP §7.4), and its last events say what was told.
    /// An event that is missing because the node stopped before writing it is told by <see cref="Tick"/>.
    /// </summary>
    public void OnRecoveryCompleted(int partition, long lastSequence)
    {
        _known[partition].Clear();
        _open[partition].Clear();
        foreach (var state in states.OfPartition(partition).Where(s => s.Health.LastContact is not null))
        {
            var health = state.Health;
            var went = state.LastEvents.GetValueOrDefault(_wentOffline);
            var told = went is not null && went.Sequence > (state.LastEvents.GetValueOrDefault(_cameOnline)?.Sequence ?? 0);
            Remember(partition, state.EntityId, new Known(state.Kind == EntityKind.Server, health.Connectivity, health.Faults, health.Faults, health.Since ?? health.LastContact!.Value, health.Reason,
                health.Connectivity == Connectivity.Offline ? health.Since : told ? went!.Time : null, told,
                AwayByServer: !IsHere(health.Connectivity) && state.ServerUnavailable)); // before the first tick looks: the server can be back by then
        }
    }

    /// <summary>Derives the follow-up events of a batch of records (the pure part of <see cref="OnRecords"/>).</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="records">Its records, in order.</param>
    /// <param name="emit">Receives each derived <c>event</c> record.</param>
    internal void Process(int partition, IReadOnlyList<LogRecord> records, Action<LogEnvelope> emit)
    {
        var known = _known[partition];
        foreach (var record in records)
        {
            var e = record.Envelope;
            if (e.Kind != RecordKinds.Health || (e.Dev?.Value ?? e.Srv?.Value) is not { } entity)
            {
                continue;
            }

            var body = record.BodyAs<HealthRecordBody>(registry);
            var previous = known.GetValueOrDefault(entity) ?? new Known(e.Dev is null, Connectivity.Unknown, [], [], e.Ts);
            var byServer = e.Dev is not null && servers.IsServerUnavailable(entity) == true;
            var next = previous with
            {
                Connectivity = body.Connectivity,
                Faults = body.Faults,
                Reason = body.Reason,
                Since = body.Connectivity == previous.Connectivity ? previous.Since : e.Ts,
                AwayByServer = !IsHere(body.Connectivity) && (previous.AwayByServer || byServer),
                ServerBack = byServer || body.Connectivity != previous.Connectivity ? null : previous.ServerBack,
            };
            if (body.Connectivity == Connectivity.Offline)
            {
                next = next with { OfflineSince = previous.OfflineSince ?? e.Ts };
                if (previous.Connectivity != Connectivity.Offline && !byServer)
                {
                    EmitFrom(emit, record, WentOffline, Severity.Offline, Reason(body.Reason), null);
                    next = next with { Told = true };
                }
            }
            else if (IsHere(body.Connectivity) && !IsHere(previous.Connectivity))
            {
                // Without a word when nobody was told that it was away. What was never heard from, or unknown by itself, comes online too.
                if (previous.Told || (previous.Connectivity == Connectivity.Unknown && !previous.AwayByServer && !byServer))
                {
                    EmitFrom(emit, record, CameOnline, Severity.Normal, Downtime(previous.OfflineSince, e.Ts), null);
                }

                next = next with { Told = false, OfflineSince = null };
            }

            if (!byServer)
            {
                foreach (var (path, severity, fault) in FaultChanges(next))
                {
                    EmitFrom(emit, record, path, severity, Fault(fault), fault);
                }

                next = next with { ToldFaults = next.Faults };
            }

            Remember(partition, entity, next);
        }
    }

    /// <summary>
    /// Tells what no record leads to (spec EVT §5): what became of a device while its server was away and did not change back with it, and an event that a node did not write
    /// any more because it stopped after the record of the health.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="now">The time.</param>
    /// <param name="emit">Receives each derived <c>event</c> record.</param>
    internal void Tick(int partition, DateTimeOffset now, Action<LogEnvelope> emit)
    {
        if (_open[partition].Count == 0)
        {
            return;
        }

        foreach (var entity in _open[partition].ToList())
        {
            var known = _known[partition][entity];
            if (servers.IsServerUnavailable(entity) is not { } byServer)
            {
                _known[partition].Remove(entity);
                _open[partition].Remove(entity);
            }
            else
            {
                Remember(partition, entity, Late(known, byServer));
            }

            Known Late(Known known, bool byServer)
            {
                if (known.Told && IsHere(known.Connectivity))
                {
                    EmitLate(CameOnline, Severity.Normal, Downtime(known.OfflineSince, known.Since), known.Since);
                    known = known with { Told = false, OfflineSince = null };
                }

                if (byServer)
                {
                    return known with { AwayByServer = !IsHere(known.Connectivity), ServerBack = null };
                }

                if (!MustBeTold(known))
                {
                    return known;
                }

                if (known.ServerBack is not { } back || now - back < ReturnTime)
                {
                    return known with { ServerBack = known.ServerBack ?? now };
                }

                if (known is { Connectivity: Connectivity.Offline, Told: false })
                {
                    EmitLate(WentOffline, Severity.Offline, Reason(known.Reason), known.AwayByServer ? back : known.Since);
                    known = known with { Told = true };
                }

                foreach (var (path, severity, fault) in FaultChanges(known))
                {
                    EmitLate(path, severity, Fault(fault), back, fault);
                }

                return known with { ToldFaults = known.Faults, ServerBack = null };
            }

            void EmitLate(string path, Severity severity, Dictionary<string, WpValue> payload, DateTimeOffset at, string? detail = null) => Emit(
                emit,
                new LogEnvelope(DeterministicId.From(entity, $"{path}:{(detail is null ? known.Since : at).ToUnixTimeMilliseconds()}:{detail}"), RecordKinds.Event, at, null, partition,
                    known.IsServer ? null : DeviceId.From(entity), known.IsServer ? ServerId.From(entity) : null, RecordOrigin.System, RecordCorrelation.None, default),
                path, severity, payload);
        }
    }

    private static bool IsHere(Connectivity connectivity) => connectivity is Connectivity.Online or Connectivity.Degraded;

    private static Dictionary<string, WpValue> Reason(string? reason) =>
        reason is null ? [] : new Dictionary<string, WpValue>(StringComparer.Ordinal) { ["reason"] = WpValue.String(reason) };

    private static Dictionary<string, WpValue> Downtime(DateTimeOffset? since, DateTimeOffset until) =>
        since is { } start && until >= start ? new Dictionary<string, WpValue>(StringComparer.Ordinal) { ["downtime"] = WpValue.Duration(until - start) } : [];

    private void Remember(int partition, Guid entity, Known known)
    {
        _known[partition][entity] = known;
        if (known.Connectivity switch
        {
            Connectivity.Offline => false,
            Connectivity.Unknown => known is { Told: false, AwayByServer: false },
            _ => known.Told,
        } || MustBeTold(known))
        {
            _open[partition].Add(entity);
        }
        else
        {
            _open[partition].Remove(entity);
        }
    }

    /// <summary>What is so now and was hidden by the server, or lost with a node that stopped.</summary>
    private static bool MustBeTold(Known known) => known is { Connectivity: Connectivity.Offline, Told: false } || FaultChanges(known).Any();

    private static IEnumerable<(string Path, Severity Severity, string Fault)> FaultChanges(Known known) => ReferenceEquals(known.Faults, known.ToldFaults)
        ? []
        : known.Faults.Except(known.ToldFaults, StringComparer.Ordinal).Select(f => (FaultRaised, Severity.Fault, f))
            .Concat(known.ToldFaults.Except(known.Faults, StringComparer.Ordinal).Select(f => (FaultCleared, Severity.Normal, f)));

    private static Dictionary<string, WpValue> Fault(string fault) => new(StringComparer.Ordinal) { ["fault"] = WpValue.String(fault) };

    private void EmitFrom(Action<LogEnvelope> emit, LogRecord source, string path, Severity severity, Dictionary<string, WpValue> payload, string? detail)
    {
        var e = source.Envelope;
        Emit(emit, e with { Id = DeterministicId.From(e.Id, detail is null ? path : $"{path}:{detail}") }, path, severity, payload);
    }

    /// <param name="emit">Receives the record.</param>
    /// <param name="frame">Its id, times, place and correlation.</param>
    /// <param name="path">The event.</param>
    /// <param name="severity">Its severity.</param>
    /// <param name="payload">What it says.</param>
    private void Emit(Action<LogEnvelope> emit, LogEnvelope frame, string path, Severity severity, Dictionary<string, WpValue> payload)
    {
        emit(frame with { Kind = RecordKinds.Event, Origin = RecordOrigin.System, Body = registry.SerializeBody(RecordKinds.Event, new EventRecordBody(path, payload, severity)) });
        metrics?.Recorded("health", severity);
    }

    /// <summary>What is remembered of a device or server.</summary>
    /// <param name="IsServer">Whether it is a server.</param>
    /// <param name="Connectivity">Its connectivity.</param>
    /// <param name="Faults">Its faults.</param>
    /// <param name="ToldFaults">Those that the events told.</param>
    /// <param name="Since">Since when it has this connectivity.</param>
    /// <param name="Reason">The reason it gave last.</param>
    /// <param name="OfflineSince">Since when it is offline, until it is back.</param>
    /// <param name="Told">Whether the last event said that it went offline.</param>
    /// <param name="AwayByServer">Whether its server was away too at some time since it is offline or unknown.</param>
    /// <param name="ServerBack">When its server was first seen back, while it stays away itself.</param>
    private sealed record Known(bool IsServer, Connectivity Connectivity, IReadOnlyList<string> Faults, IReadOnlyList<string> ToldFaults, DateTimeOffset Since, string? Reason = null,
        DateTimeOffset? OfflineSince = null, bool Told = false, bool AwayByServer = false, DateTimeOffset? ServerBack = null);
}
