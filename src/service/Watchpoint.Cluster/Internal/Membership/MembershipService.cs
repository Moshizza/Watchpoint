using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Cluster.Internal.Membership;

/// <summary>What this node says about itself in its heartbeats.</summary>
/// <param name="Id">The node id.</param>
/// <param name="Name">The display name.</param>
/// <param name="Roles">The roles.</param>
/// <param name="Version">The product version.</param>
/// <param name="Endpoints">The https and nats endpoints.</param>
/// <param name="Os">The operating system.</param>
/// <param name="SiteId">The configured <c>Site:Id</c>.</param>
internal sealed record ClusterNodeIdentity(
    NodeId Id, string Name, IReadOnlySet<NodeRole> Roles, string Version, IReadOnlyList<Uri> Endpoints, string Os, Guid SiteId)
{
    /// <summary>Gets the runtime identifier (<see cref="NodeInfo.Runtime"/>).</summary>
    public string Runtime { get; init; } = string.Empty;
}

/// <summary>
/// Membership (spec CLU §4): writes this node's heartbeat to <c>wp_members.&lt;nodeId&gt;</c> every
/// <see cref="ClusterSettings.HeartbeatInterval"/>, follows the other members' heartbeats, and shows a member that was
/// not seen for <see cref="ClusterSettings.UnreachableAfter"/> as <see cref="NodeState.Unreachable"/> (its leases expire
/// on their own). The node is <see cref="NodeState.Joining"/> until its first heartbeat is stored, then
/// <see cref="NodeState.Active"/>; <see cref="NodeState.Isolated"/> while it has no quorum. A node whose join is blocked
/// (e.g. a foreign <c>Site:Id</c>, CLU-U-081) writes no heartbeat. Heartbeats of another site are ignored.
/// </summary>
internal sealed class MembershipService : IClusterMembership
{
    private readonly IClusterKv _kv;
    private readonly ClusterNodeIdentity _self;
    private readonly ClusterSettings _settings;
    private readonly QuorumMonitor _quorum;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Func<string?> _joinBlocked;
    private readonly Func<NodeLoad> _load;
    private readonly Func<IReadOnlyList<Guid>> _hosts;
    private readonly Func<DateTimeOffset?> _standby;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Member> _members = [];
    private DateTimeOffset? _standbyUntil;
    private NodeState _state = NodeState.Joining;
    private NodeState _working = NodeState.Active;
    private string? _blockedReason;
    private long _lastFailureLog = long.MinValue;
    private ulong _firstHeartbeat;
    private ulong _ownWatched;
    private DateTimeOffset? _membersReadAt;

    public MembershipService(
        IClusterKv kv,
        ClusterNodeIdentity self,
        ClusterSettings settings,
        QuorumMonitor quorum,
        TimeProvider time,
        ILogger logger,
        Func<string?>? joinBlocked = null,
        Func<NodeLoad>? load = null,
        Func<IReadOnlyList<Guid>>? hosts = null,
        Func<DateTimeOffset?>? standbyUntil = null)
    {
        _standby = standbyUntil ?? (() => null);
        _kv = kv;
        _self = self;
        _settings = settings;
        _quorum = quorum;
        _time = time;
        _logger = logger;
        _joinBlocked = joinBlocked ?? (() => null);
        _load = load ?? (() => NodeLoad.Empty);
        _hosts = hosts ?? (() => []);
        Clocks = new PeerClocks(settings, time);
        quorum.Changed += OnQuorumChanged;
    }

    public event Action<MembershipChange>? Changed;

    public event Action<bool>? QuorumChanged;

    public NodeId Self => _self.Id;

    public bool HasQuorum => _quorum.HasQuorum;

    /// <summary>Gets the clocks of the other nodes.</summary>
    public PeerClocks Clocks { get; }

    /// <summary>Gets this node's state.</summary>
    public NodeState State
    {
        get
        {
            lock (_gate)
            {
                return Shown(_state);
            }
        }
    }

    /// <summary>Gets until when this node has time to get a licence, while it is on standby.</summary>
    public DateTimeOffset? StandbyUntil
    {
        get
        {
            lock (_gate)
            {
                return _standbyUntil;
            }
        }
    }

    /// <summary>Gets the reason the node does not join, if any (readiness reason, e.g. <c>siteId</c>).</summary>
    public string? BlockedReason => Volatile.Read(ref _blockedReason);

    /// <summary>
    /// Gets when this node had joined and read the members, or null before. The watch of <c>wp_members</c> delivers the entries
    /// in the order they were stored, so once it delivers this node's first heartbeat, every member stored before is known.
    /// </summary>
    public DateTimeOffset? MembersReadAt
    {
        get
        {
            lock (_gate)
            {
                return _membersReadAt;
            }
        }
    }

    public IReadOnlyList<NodeInfo> Members
    {
        get
        {
            lock (_gate)
            {
                return [.. _members.Values.Select(m => m.View).OrderBy(n => n.Id.Value)];
            }
        }
    }

    /// <summary>Gets when a member appeared here: first seen, or seen joining again after a restart. Null when it is not known.</summary>
    /// <param name="node">The member.</param>
    public DateTimeOffset? AppearedAt(NodeId node)
    {
        lock (_gate)
        {
            return _members.TryGetValue(node.Value, out var member) ? member.AppearedAt : null;
        }
    }

    /// <summary>
    /// Returns whether a member takes what is given to it: one that has just appeared takes nothing during its settle delay (spec CLU §6), which begins when it has
    /// read the members.
    /// </summary>
    /// <param name="node">The member.</param>
    /// <returns><see langword="false"/> for a new one, and for a node that is no member.</returns>
    public bool HasSettled(NodeId node) =>
        AppearedAt(node) is { } appeared && _time.GetUtcNow() - appeared >= _settings.SettleDelay + _settings.HeartbeatInterval + _settings.HeartbeatInterval;

    /// <summary>Shows how this node works: <see cref="NodeState.Active"/>, <see cref="NodeState.Draining"/> or <see cref="NodeState.Drained"/>, as soon as it has joined and has quorum.</summary>
    /// <param name="state">The state.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether it changed; the others are told at once.</returns>
    public async Task<bool> ShowAsync(NodeState state, CancellationToken ct)
    {
        NodeInfo? self = null;
        lock (_gate)
        {
            if (_working == state)
            {
                return false;
            }

            _working = state;
            if (!IsWorking(_state))
            {
                return true;
            }

            _state = state;
            if (_members.TryGetValue(_self.Id.Value, out var member))
            {
                member.Info = member.Info with { State = Shown(state) };
                self = member.View;
            }
        }

        if (self is not null)
        {
            Changed?.Invoke(new MembershipChange(self, MembershipChangeKind.Updated));
        }

        await HeartbeatAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Writes one heartbeat.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether the heartbeat was stored.</returns>
    public async Task<bool> HeartbeatAsync(CancellationToken ct)
    {
        var blocked = _joinBlocked();
        if (blocked is not null)
        {
            if (Interlocked.Exchange(ref _blockedReason, blocked) != blocked)
            {
                if (blocked == ClusterModule.RegistryNotLoaded)
                {
                    // Every node is here for a moment when it starts.
                    ClusterLog.JoinWaits(_logger);
                }
                else
                {
                    ClusterLog.JoinBlocked(_logger, blocked);
                }
            }

            return false;
        }

        Volatile.Write(ref _blockedReason, null);
        var now = _time.GetUtcNow();
        var standby = _standby();
        NodeState state;
        lock (_gate)
        {
            if ((_standbyUntil is null) != (standby is null))
            {
                ClusterLog.StandbyChanged(_logger, standby is not null, standby);
            }

            _standbyUntil = standby;
            state = Shown(_state == NodeState.Isolated ? _working : _state);
        }

        var info = Describe(state, now);

        // Bounded: an isolated node's write can hang, and the quorum check of the loop must still run. A quarter of the
        // quorum-loss timeout (at least one interval) leaves a slow but working store several tries before quorum is lost.
        using var attempt = new CancellationTokenSource(HeartbeatTimeout(_settings), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, attempt.Token);
        ulong revision;
        try
        {
            revision = await _kv.PutAsync(Key(_self.Id), Encode(info), linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is KvUnavailableException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            if (_time.GetElapsedTime(Interlocked.Read(ref _lastFailureLog)) >= _settings.QuorumLossTimeout)
            {
                Interlocked.Exchange(ref _lastFailureLog, _time.GetTimestamp());
                ClusterLog.HeartbeatFailed(_logger, ex.Message);
            }

            _quorum.ReportFailure();
            return false;
        }

        _quorum.ReportSuccess();
        lock (_gate)
        {
            if (_firstHeartbeat == 0)
            {
                _firstHeartbeat = revision;
                CheckMembersRead();
            }

            if (_state == NodeState.Joining)
            {
                _state = _working;
                LogJoined(_self.Id, _self.Roles, _self.Version);
            }
        }

        Observe(Describe(State, now), now);
        return true;
    }

    /// <summary>Writes a last heartbeat with state <see cref="NodeState.Left"/> (graceful stop; best effort).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the write was attempted.</returns>
    public async Task LeaveAsync(CancellationToken ct)
    {
        if (_joinBlocked() is not null)
        {
            return;
        }

        lock (_gate)
        {
            _state = NodeState.Left;
        }

        try
        {
            await _kv.PutAsync(Key(_self.Id), Encode(Describe(NodeState.Left, _time.GetUtcNow())), ct).ConfigureAwait(false);
        }
        catch (KvUnavailableException)
        {
        }
    }

    /// <summary>Applies a watched entry of <c>wp_members</c>.</summary>
    /// <param name="entry">The entry.</param>
    public void Apply(KvEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Guid.TryParse(entry.Key, out var id) || id == Guid.Empty)
        {
            return;
        }

        if (id == _self.Id.Value)
        {
            lock (_gate)
            {
                _ownWatched = Math.Max(_ownWatched, entry.Revision);
                CheckMembersRead();
            }

            return;
        }

        if (entry.Deleted)
        {
            Member? removed;
            lock (_gate)
            {
                _members.Remove(id, out removed);
            }

            if (removed is not null)
            {
                Changed?.Invoke(new MembershipChange(removed.Info with { State = NodeState.Left }, MembershipChangeKind.Left));
            }

            return;
        }

        var info = Decode(entry);
        if (info is null || info.SiteId != _self.SiteId)
        {
            return;
        }

        var now = _time.GetUtcNow();
        Clocks.Seen(info, now);
        Observe(info, now);
    }

    /// <summary>Marks the members not seen for <see cref="ClusterSettings.UnreachableAfter"/> as unreachable.</summary>
    public void CheckReachability()
    {
        var now = _time.GetUtcNow();
        List<NodeInfo>? unreachable = null;
        lock (_gate)
        {
            foreach (var member in _members.Values)
            {
                if (member.Info.Id != _self.Id && !member.Unreachable && member.Info.State != NodeState.Left
                    && now - member.SeenAt >= _settings.UnreachableAfter)
                {
                    member.Unreachable = true;
                    (unreachable ??= []).Add(member.View);
                }
            }
        }

        foreach (var node in unreachable ?? [])
        {
            ClusterLog.NodeUnreachable(_logger, node.Id.Value);
            Changed?.Invoke(new MembershipChange(node, MembershipChangeKind.Unreachable));
        }
    }

    /// <summary>How long one heartbeat write may take before it counts as failed.</summary>
    /// <param name="settings">The settings.</param>
    /// <returns>A quarter of <see cref="ClusterSettings.QuorumLossTimeout"/>, at least <see cref="ClusterSettings.HeartbeatInterval"/>.</returns>
    internal static TimeSpan HeartbeatTimeout(ClusterSettings settings) =>
        TimeSpan.FromTicks(Math.Max(settings.QuorumLossTimeout.Ticks / 4, settings.HeartbeatInterval.Ticks));

    /// <summary>Heartbeats, reachability and quorum checks every <see cref="ClusterSettings.HeartbeatInterval"/> until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_settings.HeartbeatInterval, _time);
        do
        {
            await HeartbeatAsync(ct).ConfigureAwait(false);
            CheckReachability();
            _quorum.Check();
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Follows <c>wp_members</c> until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task FollowAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var entry in _kv.WatchAsync(">", ct).ConfigureAwait(false))
                {
                    Apply(entry);
                }
            }
            catch (KvUnavailableException)
            {
                await Task.Delay(_settings.HeartbeatInterval, _time, ct).ConfigureAwait(false);
            }
        }
    }

    internal static string Key(NodeId id) => id.Value.ToString("D");

    internal static byte[] Encode(NodeInfo info) => JsonSerializer.SerializeToUtf8Bytes(
        new MemberValue(
            info.Id.Value,
            info.Name,
            [.. info.Roles.Order().Select(r => r.ToString())],
            info.State.ToString(),
            info.Version,
            [.. info.Endpoints.Select(e => e.ToString())],
            info.Os,
            info.LastHeartbeat,
            new MemberLoad(info.Load.Cpu, info.Load.MemoryBytes, info.Load.Partitions, info.Load.Connections, info.Load.Devices, info.Load.EventRate, info.Load.Backlog),
            info.SiteId,
            info.Runtime,
            info.Hosts,
            info.StandbyUntil),
        ClusterJsonContext.Default.MemberValue);

    internal static NodeInfo? Decode(KvEntry entry)
    {
        try
        {
            var value = JsonSerializer.Deserialize(entry.Value.Span, ClusterJsonContext.Default.MemberValue);
            if (value is null || value.Id == Guid.Empty || !Enum.TryParse<NodeState>(value.State, out var state))
            {
                return null;
            }

            var roles = value.Roles.Select(r => Enum.TryParse<NodeRole>(r, out var role) ? role : (NodeRole?)null).OfType<NodeRole>().ToHashSet();
            var endpoints = value.Endpoints.Select(e => Uri.TryCreate(e, UriKind.Absolute, out var uri) ? uri : null).OfType<Uri>().ToList();
            var load = value.Load is { } l ? new NodeLoad(l.Cpu, l.MemoryBytes, l.Partitions, l.Connections, l.Devices, l.EventRate) { Backlog = l.Backlog } : NodeLoad.Empty;
            return new NodeInfo(NodeId.From(value.Id), value.Name, roles, state, value.Version, endpoints, value.Os, value.Heartbeat, load)
            {
                SiteId = value.SiteId,
                Runtime = value.Runtime ?? string.Empty,
                Hosts = value.Hosts ?? [],
                StandbyUntil = value.StandbyUntil,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void LogJoined(NodeId node, IReadOnlySet<NodeRole> roles, string version)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var list = string.Join(',', roles.Order());
            ClusterLog.NodeJoined(_logger, node.Value, list, version);
        }
    }

    private NodeInfo Describe(NodeState state, DateTimeOffset now) =>
        new(_self.Id, _self.Name, _self.Roles, state, _self.Version, _self.Endpoints, _self.Os, now, _load())
        {
            SiteId = _self.SiteId,
            Runtime = _self.Runtime,
            Hosts = _hosts(),
            StandbyUntil = state is NodeState.Standby or NodeState.Draining or NodeState.Drained ? _standbyUntil : null,
        };

    private void Observe(NodeInfo info, DateTimeOffset now)
    {
        MembershipChangeKind? kind;
        NodeInfo view;
        lock (_gate)
        {
            if (!_members.TryGetValue(info.Id.Value, out var member))
            {
                member = new Member(info, now);
                _members[info.Id.Value] = member;
                kind = info.State == NodeState.Left ? MembershipChangeKind.Left : MembershipChangeKind.Joined;
            }
            else
            {
                var changed = member.Unreachable || member.Info.State != info.State || !member.Info.Roles.SetEquals(info.Roles)
                    || member.Info.Name != info.Name || member.Info.Version != info.Version;
                kind = !changed ? null : info.State == NodeState.Left ? MembershipChangeKind.Left : MembershipChangeKind.Updated;
                if (info.State == NodeState.Joining && member.Info.State != NodeState.Joining)
                {
                    member.AppearedAt = now;
                }

                member.Info = info;
                member.SeenAt = now;
                member.Unreachable = false;
            }

            view = member.View;
        }

        if (kind is { } k)
        {
            if (k == MembershipChangeKind.Joined && info.Id != _self.Id)
            {
                LogJoined(info.Id, info.Roles, info.Version);
            }
            else if (k == MembershipChangeKind.Left)
            {
                ClusterLog.NodeLeft(_logger, info.Id.Value);
            }

            Changed?.Invoke(new MembershipChange(view, k));
        }
    }

    /// <summary>Called with the gate held: an entry of an earlier run of this node (lower revision) does not count.</summary>
    private void CheckMembersRead()
    {
        if (_membersReadAt is null && _firstHeartbeat != 0 && _ownWatched >= _firstHeartbeat)
        {
            _membersReadAt = _time.GetUtcNow();
        }
    }

    private static bool IsWorking(NodeState state) => state is NodeState.Active or NodeState.Draining or NodeState.Drained;

    /// <summary>A node that works and has no licence is on standby; one that is drained shows that, whatever its licence.</summary>
    private NodeState Shown(NodeState state) => state == NodeState.Active && _standbyUntil is not null ? NodeState.Standby : state;

    private void OnQuorumChanged(bool hasQuorum)
    {
        NodeInfo? self = null;
        lock (_gate)
        {
            if (IsWorking(_state) || _state == NodeState.Isolated)
            {
                _state = hasQuorum ? _working : NodeState.Isolated;
                if (_members.TryGetValue(_self.Id.Value, out var member))
                {
                    member.Info = member.Info with { State = Shown(_state) };
                    self = member.View;
                }
            }
        }

        QuorumChanged?.Invoke(hasQuorum);
        if (self is not null)
        {
            Changed?.Invoke(new MembershipChange(self, MembershipChangeKind.Updated));
        }
    }

    private sealed class Member(NodeInfo info, DateTimeOffset seenAt)
    {
        public NodeInfo Info { get; set; } = info;

        public DateTimeOffset SeenAt { get; set; } = seenAt;

        public DateTimeOffset AppearedAt { get; set; } = seenAt;

        public bool Unreachable { get; set; }

        public NodeInfo View => Unreachable ? Info with { State = NodeState.Unreachable } : Info;
    }
}
