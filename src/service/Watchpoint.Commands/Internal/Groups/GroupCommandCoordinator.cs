using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal.Groups;

/// <summary>Receives the changes of group children from the partition workers (must not block).</summary>
internal interface ICommandGroupSink
{
    /// <summary>A child changed state.</summary>
    void Changed(Command child);

    /// <summary>A child was refused by validation (no <c>command.requested</c>).</summary>
    void ChildRefused(CommandId group, CommandId child, DeviceId? target, DateTimeOffset at, string? code = null);

    /// <summary>The state of the child of a group for a device, if there is one: a device gets one command of a group, whoever asks for it.</summary>
    CommandState? ChildOf(CommandId group, DeviceId target);

    /// <summary>Forgets the groups completed before <paramref name="before"/>, and those that never completed a day later.</summary>
    void Prune(DateTimeOffset before);
}

/// <summary>Appends and reads the group records of <c>WP_SYS</c> (CMD §10).</summary>
internal interface ICommandSysRecords
{
    ValueTask AppendAsync(LogEnvelope record, CancellationToken ct);

    /// <summary>The <c>commandGroup.requested</c> records from a sequence up to the end of the stream at the call.</summary>
    IAsyncEnumerable<LogFollowerBatch> ReadRequestedAsync(long fromSequence, CancellationToken ct);
}

/// <summary>The production <see cref="ICommandSysRecords"/>: the event log writer.</summary>
internal sealed class LogSysRecords(IEventLogWriter log, ILogConsumerFactory consumers) : ICommandSysRecords
{
    private static readonly string[] _requested = [CommandGroupRecordKinds.Requested];
    private static readonly TimeSpan _poll = TimeSpan.FromSeconds(1);

    public async IAsyncEnumerable<LogFollowerBatch> ReadRequestedAsync(long fromSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        // A follower that starts at the present end says first where that is.
        var end = 0L;
        await foreach (var start in consumers.FollowAsync(LogStream.Sys, _requested, null, 1, _poll, ct).ConfigureAwait(false))
        {
            end = start.Position;
            break;
        }

        if (end < fromSequence)
        {
            yield break;
        }

        await foreach (var batch in consumers.FollowAsync(LogStream.Sys, _requested, fromSequence, 500, _poll, ct).ConfigureAwait(false))
        {
            yield return batch;
            if (batch.Position >= end)
            {
                yield break;
            }
        }
    }

    public async ValueTask AppendAsync(LogEnvelope record, CancellationToken ct) =>
        await log.AppendGlobalAsync(LogStream.Sys, record, ct).ConfigureAwait(false);
}

/// <summary>What a group needs to be shown and retried: the request as given, without the step-up proof.</summary>
/// <param name="Id">The group id.</param>
/// <param name="Request">The request (step-up proof and idempotency key removed).</param>
/// <param name="Targets">The resolved targets, in order.</param>
/// <param name="RequestedAt">When it was requested.</param>
/// <param name="RetryOf">The group it retries.</param>
/// <param name="ClientKey">The client key, if any.</param>
/// <param name="Content">With a key: the hash of the content.</param>
/// <param name="Risk">The risk the group was decided on, if any target was known.</param>
/// <param name="Arguments">The arguments as the type of the first such target reads them.</param>
/// <param name="ExpiresAt">When the time of all its children is over.</param>
internal sealed record GroupRequest(CommandId Id, CommandRequest Request, IReadOnlyList<DeviceId> Targets, DateTimeOffset RequestedAt, CommandId? RetryOf,
    string? ClientKey = null, string? Content = null, Risk? Risk = null, IReadOnlyDictionary<string, WpValue>? Arguments = null, DateTimeOffset? ExpiresAt = null);

/// <summary>
/// The groups and their counters (spec CMD §10), on every node: from the group records of <c>WP_SYS</c> (<see cref="GroupFollower"/>)
/// and from the processor, which tells every change of a child, whichever node runs it. The two come in any order. The node that
/// writes (<see cref="Write"/>) appends <c>commandGroup.progress</c> at most every 500 ms per group and
/// <c>commandGroup.completed</c> once every child is terminal (log 2430); these records name the children that ended, so a node
/// that starts later finds them. Groups are kept for the read cache's 24 h after completion.
/// </summary>
internal sealed class GroupCommandCoordinator : ICommandGroupSink, IAsyncDisposable
{
    /// <summary>The shortest interval between two progress records of a group.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>The most children one record names (about 130 bytes each).</summary>
    public const int MaxEndedPerRecord = 2_000;

    /// <summary>How long after its request a group can still be of interest: a day until its commands start, a day after its end.</summary>
    public static readonly TimeSpan Kept = CommandsOptions.MaxNotBeforeAhead + CommandsOptions.ReadCacheRetention + TimeSpan.FromHours(2);

    private static readonly TimeSpan _repeatAppend = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<CommandId, GroupState> _groups = new();
    private readonly ConcurrentDictionary<Task, byte> _appends = new();
    private readonly ICommandSysRecords _sys;
    private readonly ILogRecordTypeRegistry _registry;
    private readonly CommandsOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<GroupCommandCoordinator> _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<(UserId, string), (CommandId Group, DateTimeOffset At)> _keys = [];
    private volatile bool _writing;

    public GroupCommandCoordinator(ICommandSysRecords sys, ILogRecordTypeRegistry registry, CommandsOptions options, TimeProvider time, ILogger<GroupCommandCoordinator> logger)
    {
        _sys = sys;
        _registry = registry;
        _options = options;
        _time = time;
        _logger = logger;
        CommandRecordCodec.RegisterGroups(registry);
    }

    /// <summary>Records the group (<c>commandGroup.requested</c>, awaited) before its children are requested.</summary>
    public async Task BeginAsync(GroupRequest group, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(group);
        var state = new GroupState(group.RequestedAt);
        state.Start(group);
        _groups[group.Id] = state;
        var request = group.Request;
        var body = new CommandGroupRequestedBody(group.Id, request.Path, request.Arguments, request.Issuer, group.Targets.Count, group.Targets, group.RetryOf,
            group.ClientKey, group.Content, request.Reason, request.Priority, request.Timeout, group.ExpiresAt);
        await _sys.AppendAsync(Envelope(CommandGroupRecordKinds.Requested, group.Request, group.Id, body, group.RequestedAt), ct).ConfigureAwait(false);
    }

    /// <summary>Does something for a group while the caller goes on; a stop of the node ends it.</summary>
    /// <param name="group">The group.</param>
    /// <param name="work">The work.</param>
    public void InBackground(CommandId group, Func<CancellationToken, Task> work)
    {
        var running = Task.Run(async () =>
        {
            try
            {
                await work(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                // Node stopping.
            }
#pragma warning disable CA1031 // Nobody waits for it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                CommandsLog.GroupRecordFailed(_logger, ex, group.Value);
            }
        });
        _appends.TryAdd(running, 0);
        _ = running.ContinueWith(t => _appends.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Whether this node writes the progress and the end of the groups: the owner of partition 0, once it has read what is in the log.
    /// The first thing it does is what the node before it did not write any more.
    /// </summary>
    /// <param name="writes">Whether it writes from now on.</param>
    public void Write(bool writes)
    {
        _writing = writes;
        if (!writes)
        {
            return;
        }

        foreach (var group in _groups.Values)
        {
            lock (group)
            {
                if (group.Request is not null && group.HasUnwritten)
                {
                    Publish(group, _time.GetUtcNow());
                }
            }
        }
    }

    /// <summary>A record of <c>WP_SYS</c>, in the order of the stream, written by any node.</summary>
    /// <param name="record">A readable <c>commandGroup.*</c> record.</param>
    public void Apply(LogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var envelope = record.Envelope;
        if (envelope.Kind == CommandGroupRecordKinds.Requested)
        {
            Requested(record.BodyAs<CommandGroupRequestedBody>(_registry), envelope);
        }
        else if (envelope.Kind is CommandGroupRecordKinds.Progress or CommandGroupRecordKinds.Completed)
        {
            Written(record.BodyAs<CommandGroupProgressBody>(_registry), envelope.Kind == CommandGroupRecordKinds.Completed);
        }
    }

    /// <summary>Forgets a group that got no children: the same request was recorded first by another node.</summary>
    public void Withdraw(CommandId id) => _groups.TryRemove(id, out _);

    /// <summary>A group, if it is known.</summary>
    public GroupRequest? Find(CommandId id) => Known(id)?.Request;

    /// <summary>
    /// The group with its counters and children. With <paramref name="visible"/>, they cover only those devices (spec CMD §11),
    /// and a group without any of them is <see langword="null"/> like an unknown one.
    /// </summary>
    public CommandGroup? View(CommandId id, IReadOnlySet<DeviceId>? visible = null)
    {
        if (Known(id) is not { } group)
        {
            return null;
        }

        lock (group)
        {
            var share = group.ShareOf(visible);
            if (share is null)
            {
                return null;
            }

            var request = group.Request!;
            return new CommandGroup(id, request.Request.Path, request.Request.Issuer, request.RequestedAt, share.Counters,
                [.. share.Targets.Select(i => request.Targets[i]).Select(t => group.Children.TryGetValue(t, out var c)
                    ? new CommandGroupChild(t, c.Id, c.State, c.Refusal) : new CommandGroupChild(t, null, CommandState.Requested))],
                request.RetryOf, share.CompletedAt);
        }
    }

    /// <summary>
    /// The live item of the group, counted like <see cref="View"/>. It is computed once per change and set of visible devices,
    /// however many subscribers share that set; only the issuer's name is read again, as it is now.
    /// </summary>
    public CommandGroupLiveItem? Item(CommandId id, IReadOnlySet<DeviceId>? visible, IUserNames names)
    {
        if (Known(id) is not { } group)
        {
            return null;
        }

        lock (group)
        {
            var share = group.ShareOf(visible);
            if (share is null)
            {
                return null;
            }

            var request = group.Request!;
            var c = share.Counters;
            var item = share.Item ??= new(id.Value, request.Request.Path.Value, request.Request.Issuer.Identity.Value, request.RequestedAt,
                c.Total, c.Succeeded, c.Failed, c.TimedOut, c.Verified, c.Unverified, c.Rejected, c.Pending, request.RetryOf?.Value, share.CompletedAt);
            var name = names.NameOf(request.Request.Issuer.Identity);
            return item.IssuerUserName == name ? item : share.Item = item with { IssuerUserName = name };
        }
    }

    /// <summary>The targets whose child failed, timed out or expired (what "retry failed" sends again).</summary>
    public IReadOnlyList<DeviceId> FailedTargets(CommandId id)
    {
        if (Known(id) is not { } group)
        {
            return [];
        }

        lock (group)
        {
            return [.. group.Request!.Targets.Where(t => group.Children.TryGetValue(t, out var c)
                && c.State is CommandState.Failed or CommandState.TimedOut or CommandState.Expired)];
        }
    }

    /// <summary>
    /// The devices that got no command although the time of their group is over, on the node that writes: the node that took the request was
    /// gone before it had asked for them.
    /// </summary>
    public IReadOnlyList<(GroupRequest Group, IReadOnlyList<DeviceId> Targets)> Missing()
    {
        if (!_writing)
        {
            return [];
        }

        var before = _time.GetUtcNow() - _options.MissingAfter;
        var missing = new List<(GroupRequest, IReadOnlyList<DeviceId>)>();
        foreach (var group in _groups.Values)
        {
            lock (group)
            {
                if (group is { Request: { } request, CompletedAt: null } && request.ExpiresAt <= before)
                {
                    List<DeviceId> targets = [.. request.Targets.Where(t => !group.Children.ContainsKey(t))];
                    if (targets.Count > 0)
                    {
                        missing.Add((request, targets));
                    }
                }
            }
        }

        return missing;
    }

    public CommandState? ChildOf(CommandId group, DeviceId target)
    {
        if (!_groups.TryGetValue(group, out var known))
        {
            return null;
        }

        lock (known)
        {
            return known.Children.TryGetValue(target, out var child) ? child.State : null;
        }
    }

    public void Changed(Command child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child.GroupId is { } id)
        {
            var terminal = CommandStateMachine.IsTerminal(child);
            Update(id, child.Target, new Child(child.Id, child.State, terminal, terminal ? InLog(child.VerifiedAt ?? child.CompletedAt ?? _time.GetUtcNow()) : null));
        }
    }

    public void ChildRefused(CommandId group, CommandId child, DeviceId? target, DateTimeOffset at, string? code = null)
    {
        if (target is { } device)
        {
            Update(group, device, new Child(child, CommandState.Rejected, Terminal: true, InLog(at), Refusal: code));
        }
    }

    public void Prune(DateTimeOffset before)
    {
        var never = before + CommandsOptions.ReadCacheRetention - Kept;
        foreach (var (id, group) in _groups)
        {
            if (group.CompletedAt is { } done ? done <= before : group.Since <= never)
            {
                _groups.TryRemove(id, out _);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var group in _groups.Values)
        {
            lock (group)
            {
                group.Timer?.Dispose();
            }
        }

        await Task.WhenAll(_appends.Keys).ConfigureAwait(false);
        _stop.Dispose();
    }

    /// <summary>A time as the log keeps it, in milliseconds: the node that ran the child shows the same end as the others.</summary>
    private static DateTimeOffset InLog(DateTimeOffset at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMillisecond));

    private GroupState? Known(CommandId id) => _groups.TryGetValue(id, out var group) && group.Request is not null ? group : null;

    private void Requested(CommandGroupRequestedBody body, LogEnvelope envelope)
    {
        if (body.ClientKey is { } key && !IsFirst((body.Issuer.Identity, key), body.GroupId, envelope.Ts))
        {
            return; // the same request on two nodes: the first record counts, this one got no children
        }

        var group = _groups.GetOrAdd(body.GroupId, _ => new GroupState(envelope.Ts));
        lock (group)
        {
            if (group.Request is not null)
            {
                return; // requested here
            }

            var request = new CommandRequest(new CommandTargetSpec.Devices(body.Targets), body.Path, body.Args, body.Issuer, body.Reason, null, null, body.Priority, null,
                body.Timeout, envelope.Corr with { Command = null });
            group.Since = envelope.Ts;
            group.Start(new GroupRequest(body.GroupId, request, body.Targets, envelope.Ts, body.RetryOf, body.ClientKey, body.Content,
                ExpiresAt: body.ExpiresAt ?? envelope.Ts + CommandsOptions.MaxNotBeforeAhead + _options.DefaultExpiry + _options.ApprovalWindow)); // not said by older records
            Recount(group); // with the children that were faster
            Progressed?.Invoke(body.GroupId);
        }
    }

    /// <summary>Whether a group holds its client key, going through the records in order (like <see cref="GroupClientKeys"/>).</summary>
    private bool IsFirst((UserId, string) key, CommandId group, DateTimeOffset at)
    {
        if (_keys.TryGetValue(key, out var first) && first.At + _options.IdempotencyWindow > at)
        {
            return first.Group == group;
        }

        foreach (var (old, held) in _keys)
        {
            if (held.At + _options.IdempotencyWindow <= at)
            {
                _keys.Remove(old);
            }
        }

        _keys[key] = (group, at);
        return true;
    }

    private void Written(CommandGroupProgressBody body, bool completed)
    {
        if (Known(body.GroupId) is not { } group)
        {
            return;
        }

        if (completed && body.Ended is null)
        {
            _groups.TryRemove(body.GroupId, out _); // from before the records named the children: it stays unknown, as it was then
            return;
        }

        lock (group)
        {
            foreach (var end in body.Ended ?? [])
            {
                if (end.Target >= 0 && end.Target < group.Request!.Targets.Count)
                {
                    var target = group.Request.Targets[end.Target];
                    group.Children[target] = group.Children.TryGetValue(target, out var child) && child.Terminal
                        ? child with { Written = true } : new Child(end.Id, end.State, Terminal: true, end.At, Written: true, end.Refusal);
                }
            }

            group.CompletedWritten |= completed;
            Recount(group);
        }

        Touched?.Invoke(body.GroupId);
    }

    private void Update(CommandId id, DeviceId target, Child child)
    {
        // A child can be known before its group: its partition is read apart from WP_SYS.
        var group = _groups.GetOrAdd(id, _ => new GroupState(_time.GetUtcNow()));
        lock (group)
        {
            if (group.Children.TryGetValue(target, out var previous) && previous.Terminal)
            {
                return;
            }

            group.Children[target] = child;
            if (group.Request is not null)
            {
                Recount(group);
            }
        }

        Touched?.Invoke(id);
    }

    /// <summary>Raised with the group id at every change of a child, on the thread that brought it.</summary>
    public event Action<CommandId>? Touched;

    /// <summary>Tells the new counters, if they are new: at once when the group is complete, else at most every 500 ms (under the group's lock).</summary>
    private void Recount(GroupState group)
    {
        group.Version++;
        var counters = group.Counters();
        if (counters == group.Told)
        {
            return; // e.g. queued or dispatched: the counters did not change
        }

        var now = _time.GetUtcNow();
        if (counters.Pending == 0)
        {
            group.CompletedAt ??= group.Children.Values.Max(c => c.EndedAt);
            group.Version++;
            Publish(group, now);
        }
        else if (group.LastProgress is not { } last || now - last >= ProgressInterval)
        {
            Publish(group, now);
        }
        else
        {
            FlushAfter(group, last + ProgressInterval - now);
        }
    }

    private void FlushAfter(GroupState group, TimeSpan delay)
    {
        if (!_stop.IsCancellationRequested)
        {
            group.Timer ??= _time.CreateTimer(_ => Flush(group), null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void Flush(GroupState group)
    {
        lock (group)
        {
            group.Timer?.Dispose();
            group.Timer = null;
            if (group.Told == group.Counters() && !(_writing && group.HasUnwritten))
            {
                return;
            }

            // A timer that fires a little early, or late after another publish, keeps the 500 ms spacing.
            var now = _time.GetUtcNow();
            if (group.LastProgress is { } last && now - last < ProgressInterval)
            {
                FlushAfter(group, last + ProgressInterval - now);
                return;
            }

            Publish(group, now);
        }
    }

    /// <summary>Raised with the group id when its counters are told, at most every 500 ms and at its end (under the group's lock; live <c>commandGroups</c>, CMD §11).</summary>
    public event Action<CommandId>? Progressed;

    /// <summary>Tells the counters: to the live topic of this node, and in a record when this node writes them (under the group's lock).</summary>
    private void Publish(GroupState group, DateTimeOffset now)
    {
        // A pending flush would publish again right after this record.
        group.Timer?.Dispose();
        group.Timer = null;
        group.LastProgress = now;
        group.Told = group.Counters();
        if (_writing)
        {
            var previous = group.LastAppend;
            var append = Task.Run(() => AppendAsync(group, previous));
            group.LastAppend = append;
            _appends.TryAdd(append, 0);
            _ = append.ContinueWith(t => _appends.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        Progressed?.Invoke(group.Request!.Id);
    }

    /// <summary>Appends what is not written yet, after the record before it. What fails is written again later.</summary>
    private async Task AppendAsync(GroupState group, Task previous)
    {
        await previous.ConfigureAwait(false); // in order per group
        for (var first = true; ; first = false)
        {
            Unwritten? next;
            DateTimeOffset now;
            lock (group)
            {
                now = _time.GetUtcNow();
                if (first && _writing && group.CompletedAt is null && group.LastRecord is { } last && now - last < ProgressInterval)
                {
                    // The record before this one waited for the log and told of this one too.
                    group.Told = null;
                    FlushAfter(group, last + ProgressInterval - now);
                    return;
                }

                next = _writing ? group.TakeUnwritten(MaxEndedPerRecord) : null;
                if (next is not null)
                {
                    // The next one keeps its distance from the time in the log, not from the decision to write.
                    group.LastRecord = group.LastProgress = now;
                }
            }

            if (next is null)
            {
                return;
            }

            var request = group.Request!;
            try
            {
                var record = Envelope(next.Completed ? CommandGroupRecordKinds.Completed : CommandGroupRecordKinds.Progress, request.Request, request.Id,
                    new CommandGroupProgressBody(request.Id, next.Counters, next.Ended), now);
                if (next.Completed)
                {
                    // The same id on every node: the log takes it once when the writer changes at that moment.
                    record = record with { Id = PartitionOperation.RecordId(request.Id.Value, Guid.Empty, 0) };
                }

                await _sys.AppendAsync(record, _stop.Token).ConfigureAwait(false);
                if (next.Completed)
                {
                    CommandsLog.GroupCompleted(_logger, request.Id.Value, next.Counters);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return; // Node stopping.
            }
#pragma warning disable CA1031 // Nobody waits for it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                CommandsLog.GroupRecordFailed(_logger, ex, request.Id.Value);
                lock (group)
                {
                    group.PutBack(next);
                    FlushAfter(group, _repeatAppend);
                }

                return;
            }

            if (!next.More)
            {
                return;
            }
        }
    }

    private LogEnvelope Envelope<TBody>(string kind, CommandRequest request, CommandId group, TBody body, DateTimeOffset now) =>
        new(Guid.CreateVersion7(now), kind, now, Src: null, P: 0, Dev: null, Srv: null, CommandRecordCodec.Origin(request.Issuer),
            (request.Correlation ?? RecordCorrelation.None) with { Command = group }, _registry.SerializeBody(kind, body));

    /// <param name="Id">The command.</param>
    /// <param name="State">Its state.</param>
    /// <param name="Terminal">Whether it ended.</param>
    /// <param name="EndedAt">When, by its record: the same on every node.</param>
    /// <param name="Written">Whether a group record names its end.</param>
    /// <param name="Refusal">The code of the check that refused it.</param>
    private readonly record struct Child(CommandId Id, CommandState State, bool Terminal, DateTimeOffset? EndedAt, bool Written = false, string? Refusal = null);

    /// <summary>What the next record of a group says.</summary>
    private sealed record Unwritten(bool Completed, CommandGroupCounters Counters, IReadOnlyList<CommandGroupChildEnd> Ended, bool More);

    /// <summary>The targets of a group that one set of visible devices covers, and their counts at a version of the group.</summary>
    private sealed class Share(int[] targets)
    {
        /// <summary>Gets the positions in <see cref="GroupRequest.Targets"/>.</summary>
        public int[] Targets { get; } = targets;

        public long Version { get; set; } = -1;

        public CommandGroupCounters Counters { get; set; } = null!;

        public DateTimeOffset? CompletedAt { get; set; }

        public CommandGroupLiveItem? Item { get; set; }
    }

    private sealed class SameTargets : IEqualityComparer<int[]>
    {
        public static readonly SameTargets Instance = new();

        public bool Equals(int[]? x, int[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(int[] obj)
        {
            var hash = default(HashCode);
            foreach (var i in obj)
            {
                hash.Add(i);
            }

            return hash.ToHashCode();
        }
    }

    private sealed class GroupState(DateTimeOffset since)
    {
        // The targets a set of visible devices covers never change, so they are looked up once per set; equal results share one.
        private readonly ConditionalWeakTable<IReadOnlySet<DeviceId>, Share> _bySet = [];
        private readonly Dictionary<int[], Share> _shares = new(SameTargets.Instance);
        private Share? _whole;

        /// <summary>Gets or sets the request; <see langword="null"/> while only children are known.</summary>
        public GroupRequest? Request { get; private set; }

        /// <summary>Gets or sets when it was requested, or first heard of.</summary>
        public DateTimeOffset Since { get; set; } = since;

        public Dictionary<DeviceId, Child> Children { get; } = [];

        /// <summary>Gets or sets the number of the last change of a child or of the completion.</summary>
        public long Version { get; set; }

        public DateTimeOffset? LastProgress { get; set; }

        /// <summary>Gets or sets the time of the last record this node wrote.</summary>
        public DateTimeOffset? LastRecord { get; set; }

        public DateTimeOffset? CompletedAt { get; set; }

        /// <summary>Gets or sets the counters told last, to the live topic and in a record.</summary>
        public CommandGroupCounters? Told { get; set; }

        /// <summary>Gets or sets a value indicating whether <c>commandGroup.completed</c> is in the log, or on its way.</summary>
        public bool CompletedWritten { get; set; }

        /// <summary>Gets a value indicating whether the log lacks the end of the group or of a child.</summary>
        public bool HasUnwritten => (CompletedAt is not null && !CompletedWritten) || Children.Values.Any(c => c is { Terminal: true, Written: false });

        public ITimer? Timer { get; set; }

        public Task LastAppend { get; set; } = Task.CompletedTask;

        private CommandGroupCounters? _written;

        /// <summary>The group is requested: nothing of its children is told yet.</summary>
        public void Start(GroupRequest request)
        {
            Request = request;
            Told = _written = new CommandGroupCounters(request.Targets.Count, 0, 0, 0, 0, 0, 0, request.Targets.Count);
        }

        /// <summary>What the log lacks, at most <paramref name="most"/> children at once; it counts as written from now on.</summary>
        public Unwritten? TakeUnwritten(int most)
        {
            var targets = Request!.Targets;
            var ended = new List<CommandGroupChildEnd>();
            var more = false;
            for (var i = 0; i < targets.Count && !more; i++)
            {
                if (Children.TryGetValue(targets[i], out var child) && child is { Terminal: true, Written: false })
                {
                    if (ended.Count == most)
                    {
                        more = true;
                        break;
                    }

                    ended.Add(new CommandGroupChildEnd(i, child.Id, child.State, child.EndedAt!.Value, child.Refusal));
                }
            }

            var counters = Counters();
            var completed = !more && CompletedAt is not null && !CompletedWritten;
            if (ended.Count == 0 && !completed && (counters == _written || CompletedWritten))
            {
                return null;
            }

            foreach (var end in ended)
            {
                Children[targets[end.Target]] = Children[targets[end.Target]] with { Written = true };
            }

            CompletedWritten |= completed;
            _written = counters;
            return new Unwritten(completed, counters, ended, more);
        }

        public void PutBack(Unwritten record)
        {
            foreach (var end in record.Ended)
            {
                var target = Request!.Targets[end.Target];
                Children[target] = Children[target] with { Written = false };
            }

            CompletedWritten &= !record.Completed;
            _written = null;
        }

        /// <summary>The counts of all targets.</summary>
        public CommandGroupCounters Counters() => ShareOf(null)!.Counters;

        /// <summary>The share of <paramref name="visible"/> (<see langword="null"/>: all), counted now; <see langword="null"/> when it covers no target.</summary>
        public Share? ShareOf(IReadOnlySet<DeviceId>? visible)
        {
            Share? share;
            if (visible is null)
            {
                share = _whole ??= new([.. Enumerable.Range(0, Request!.Targets.Count)]);
            }
            else if (!_bySet.TryGetValue(visible, out share))
            {
                int[] targets = [.. Enumerable.Range(0, Request!.Targets.Count).Where(i => visible.Contains(Request!.Targets[i]))];
                if (!_shares.TryGetValue(targets, out share))
                {
                    _shares[targets] = share = new(targets);
                }

                _bySet.Add(visible, share);
            }

            if (share.Targets.Length == 0)
            {
                return null;
            }

            if (share.Version != Version)
            {
                Count(share);
                share.Version = Version;
            }

            return share;
        }

        private void Count(Share share)
        {
            int succeeded = 0, failed = 0, timedOut = 0, verified = 0, unverified = 0, rejected = 0, terminal = 0;
            DateTimeOffset? last = null;
            foreach (var i in share.Targets)
            {
                if (!Children.TryGetValue(Request!.Targets[i], out var child))
                {
                    continue;
                }

                if (child.Terminal)
                {
                    terminal++;
                    last = last is { } l && l > child.EndedAt ? l : child.EndedAt;
                }

                switch (child.State)
                {
                    case CommandState.Succeeded:
                        succeeded++;
                        break;
                    case CommandState.Verified:
                        succeeded++;
                        verified++;
                        break;
                    case CommandState.Unverified:
                        succeeded++;
                        unverified++;
                        break;
                    case CommandState.Failed or CommandState.Expired or CommandState.Cancelled:
                        failed++;
                        break;
                    case CommandState.TimedOut:
                        timedOut++;
                        break;
                    case CommandState.Rejected:
                        rejected++;
                        break;
                }
            }

            var total = share.Targets.Length;
            share.Counters = new CommandGroupCounters(total, succeeded, failed, timedOut, verified, unverified, rejected, total - terminal);
            share.CompletedAt = total == Request!.Targets.Count ? CompletedAt : terminal == total ? last : null;
            share.Item = null;
        }
    }
}
