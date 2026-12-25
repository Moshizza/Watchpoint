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
    void ChildRefused(CommandId group, CommandId child, DeviceId? target);

    /// <summary>Forgets the groups completed before <paramref name="before"/>.</summary>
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
internal sealed record GroupRequest(CommandId Id, CommandRequest Request, IReadOnlyList<DeviceId> Targets, DateTimeOffset RequestedAt, CommandId? RetryOf,
    string? ClientKey = null, string? Content = null, Risk? Risk = null, IReadOnlyDictionary<string, WpValue>? Arguments = null);

/// <summary>
/// The counters of the groups (spec CMD §10): fed by the processor with every change of a child, publishes
/// <c>commandGroup.progress</c> at most every 500 ms per group and <c>commandGroup.completed</c> once every child is
/// terminal (log 2430). Groups are kept in memory for the read cache's 24 h after completion.
/// </summary>
internal sealed class GroupCommandCoordinator : ICommandGroupSink, IAsyncDisposable
{
    /// <summary>The shortest interval between two progress records of a group.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);

    private readonly ConcurrentDictionary<CommandId, GroupState> _groups = new();
    private readonly ConcurrentDictionary<Task, byte> _appends = new();
    private readonly ICommandSysRecords _sys;
    private readonly ILogRecordTypeRegistry _registry;
    private readonly TimeProvider _time;
    private readonly ILogger<GroupCommandCoordinator> _logger;
    private readonly CancellationTokenSource _stop = new();

    public GroupCommandCoordinator(ICommandSysRecords sys, ILogRecordTypeRegistry registry, TimeProvider time, ILogger<GroupCommandCoordinator> logger)
    {
        _sys = sys;
        _registry = registry;
        _time = time;
        _logger = logger;
        CommandRecordCodec.RegisterGroups(registry);
    }

    /// <summary>Records the group (<c>commandGroup.requested</c>, awaited) before its children are requested.</summary>
    public async Task BeginAsync(GroupRequest group, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(group);
        _groups[group.Id] = new GroupState(group);
        var request = group.Request;
        var body = new CommandGroupRequestedBody(group.Id, request.Path, request.Arguments, request.Issuer, group.Targets.Count, group.Targets, group.RetryOf,
            group.ClientKey, group.Content);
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

    /// <summary>Forgets a group that got no children: the same request was recorded first by another node.</summary>
    public void Withdraw(CommandId id) => _groups.TryRemove(id, out _);

    /// <summary>A group, if it is known (in memory since its request).</summary>
    public GroupRequest? Find(CommandId id) => _groups.TryGetValue(id, out var group) ? group.Request : null;

    /// <summary>
    /// The group with its counters and children. With <paramref name="visible"/>, they cover only those devices (spec CMD §11),
    /// and a group without any of them is <see langword="null"/> like an unknown one.
    /// </summary>
    public CommandGroup? View(CommandId id, IReadOnlySet<DeviceId>? visible = null)
    {
        if (!_groups.TryGetValue(id, out var group))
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

            var request = group.Request;
            return new CommandGroup(id, request.Request.Path, request.Request.Issuer, request.RequestedAt, share.Counters,
                [.. share.Targets.Select(i => request.Targets[i]).Select(t => group.Children.TryGetValue(t, out var c)
                    ? new CommandGroupChild(t, c.Id, c.State) : new CommandGroupChild(t, null, CommandState.Requested))],
                request.RetryOf, share.CompletedAt);
        }
    }

    /// <summary>
    /// The live item of the group, counted like <see cref="View"/>. It is computed once per change and set of visible devices,
    /// however many subscribers share that set; only the issuer's name is read again, as it is now.
    /// </summary>
    public CommandGroupLiveItem? Item(CommandId id, IReadOnlySet<DeviceId>? visible, IUserNames names)
    {
        if (!_groups.TryGetValue(id, out var group))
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

            var request = group.Request;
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
        if (!_groups.TryGetValue(id, out var group))
        {
            return [];
        }

        lock (group)
        {
            return [.. group.Request.Targets.Where(t => group.Children.TryGetValue(t, out var c)
                && c.State is CommandState.Failed or CommandState.TimedOut or CommandState.Expired)];
        }
    }

    public void Changed(Command child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child.GroupId is { } id && _groups.TryGetValue(id, out var group))
        {
            Update(group, child.Target, new Child(child.Id, child.State, CommandStateMachine.IsTerminal(child)));
        }
    }

    public void ChildRefused(CommandId group, CommandId child, DeviceId? target)
    {
        if (target is { } device && _groups.TryGetValue(group, out var state))
        {
            Update(state, device, new Child(child, CommandState.Rejected, Terminal: true));
        }
    }

    /// <summary>Forgets the groups completed before <paramref name="before"/>.</summary>
    public void Prune(DateTimeOffset before)
    {
        foreach (var (id, group) in _groups)
        {
            if (group.CompletedAt is { } done && done <= before)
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

    private void Update(GroupState group, DeviceId target, Child child)
    {
        lock (group)
        {
            if (group.CompletedAt is not null || (group.Children.TryGetValue(target, out var previous) && previous.Terminal))
            {
                return;
            }

            var now = _time.GetUtcNow();
            var before = group.Counters();
            group.Children[target] = child with { EndedAt = child.Terminal ? now : null };
            group.Version++;
            if (group.Counters() == before)
            {
                return; // e.g. queued or dispatched: the counters did not change
            }

            group.Dirty = true;
            if (group.Children.Count == group.Request.Targets.Count && group.Children.Values.All(c => c.Terminal))
            {
                Complete(group, now);
                return;
            }

            if (group.LastProgress is not { } last || now - last >= ProgressInterval)
            {
                Publish(group, CommandGroupRecordKinds.Progress, now);
            }
            else
            {
                group.Timer ??= _time.CreateTimer(_ => Flush(group), null, last + ProgressInterval - now, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void Flush(GroupState group)
    {
        lock (group)
        {
            group.Timer?.Dispose();
            group.Timer = null;
            if (!group.Dirty || group.CompletedAt is not null)
            {
                return;
            }

            // A timer that fires a little early, or late after another publish, keeps the 500 ms spacing.
            var now = _time.GetUtcNow();
            if (group.LastProgress is { } last && now - last < ProgressInterval)
            {
                group.Timer = _time.CreateTimer(_ => Flush(group), null, last + ProgressInterval - now, Timeout.InfiniteTimeSpan);
                return;
            }

            Publish(group, CommandGroupRecordKinds.Progress, now);
        }
    }

    private void Complete(GroupState group, DateTimeOffset now)
    {
        group.Timer?.Dispose();
        group.Timer = null;
        group.CompletedAt = now;
        group.Version++;
        var counters = group.Counters();
        Publish(group, CommandGroupRecordKinds.Completed, now);
        CommandsLog.GroupCompleted(_logger, group.Request.Id.Value, counters);
    }

    /// <summary>Raised with the group id when a progress or completion record is published (under the group's lock; live <c>commandGroups</c>, CMD §11).</summary>
    public event Action<CommandId>? Progressed;

    /// <summary>Appends a progress or completion record (in the background; called under the group's lock).</summary>
    private void Publish(GroupState group, string kind, DateTimeOffset now)
    {
        // A pending flush would publish again right after this record.
        group.Timer?.Dispose();
        group.Timer = null;
        group.LastProgress = now;
        group.Dirty = false;
        var envelope = Envelope(kind, group.Request.Request, group.Request.Id, new CommandGroupProgressBody(group.Request.Id, group.Counters()), now);
        var previous = group.LastAppend;
        var append = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false); // in order per group
                await _sys.AppendAsync(envelope, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                // Node stopping.
            }
            catch (Exception ex)
            {
                CommandsLog.GroupRecordFailed(_logger, ex, group.Request.Id.Value);
            }
        });
        group.LastAppend = append;
        Progressed?.Invoke(group.Request.Id);
        _appends.TryAdd(append, 0);
        _ = append.ContinueWith(t => _appends.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private LogEnvelope Envelope<TBody>(string kind, CommandRequest request, CommandId group, TBody body, DateTimeOffset now) =>
        new(Guid.CreateVersion7(now), kind, now, Src: null, P: 0, Dev: null, Srv: null, CommandRecordCodec.Origin(request.Issuer),
            (request.Correlation ?? RecordCorrelation.None) with { Command = group }, _registry.SerializeBody(kind, body));

    private readonly record struct Child(CommandId Id, CommandState State, bool Terminal, DateTimeOffset? EndedAt = null);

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

    private sealed class GroupState(GroupRequest request)
    {
        // The targets a set of visible devices covers never change, so they are looked up once per set; equal results share one.
        private readonly ConditionalWeakTable<IReadOnlySet<DeviceId>, Share> _bySet = [];
        private readonly Dictionary<int[], Share> _shares = new(SameTargets.Instance);
        private Share? _whole;

        public GroupRequest Request { get; } = request;

        public Dictionary<DeviceId, Child> Children { get; } = [];

        /// <summary>Gets or sets the number of the last change of a child or of the completion.</summary>
        public long Version { get; set; }

        public DateTimeOffset? LastProgress { get; set; }

        public DateTimeOffset? CompletedAt { get; set; }

        public bool Dirty { get; set; }

        public ITimer? Timer { get; set; }

        public Task LastAppend { get; set; } = Task.CompletedTask;

        /// <summary>The counts of all targets.</summary>
        public CommandGroupCounters Counters() => ShareOf(null)!.Counters;

        /// <summary>The share of <paramref name="visible"/> (<see langword="null"/>: all), counted now; <see langword="null"/> when it covers no target.</summary>
        public Share? ShareOf(IReadOnlySet<DeviceId>? visible)
        {
            Share? share;
            if (visible is null)
            {
                share = _whole ??= new([.. Enumerable.Range(0, Request.Targets.Count)]);
            }
            else if (!_bySet.TryGetValue(visible, out share))
            {
                int[] targets = [.. Enumerable.Range(0, Request.Targets.Count).Where(i => visible.Contains(Request.Targets[i]))];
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
                if (!Children.TryGetValue(Request.Targets[i], out var child))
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
            share.CompletedAt = total == Request.Targets.Count ? CompletedAt : terminal == total ? last : null;
            share.Item = null;
        }
    }
}
