using System.Threading.Channels;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Partitions;

/// <summary>
/// Brings the partitions that run on other nodes to the modules that show them (spec PIP §7.5): reads the whole log behind its end and
/// hands the records of these partitions to every <see cref="IPartitionFollower"/>. One loop does everything for them, so a followed
/// partition has a single writer like one that runs here; a partition is taken out of it before its worker is recovered.
/// Not used on a single node.
/// </summary>
internal sealed class PartitionFollower : IAsyncDisposable
{
    /// <summary>How often the end of the log is read.</summary>
    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(50);

    private const int MaxBatch = 500;

    private static readonly TimeSpan _retryDelay = TimeSpan.FromSeconds(1);

    private readonly PartitionServices _services;
    private readonly ILogConsumerFactory _consumers;
    private readonly TimeSpan _pollInterval;
    private readonly IReadOnlyList<IPartitionFollower> _followers;
    private readonly PartitionContext[] _contexts = [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(p => new PartitionContext(p, null))];
    private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();

    // Only the loop writes these. A partition is followed from the moment it is not run here; it is behind until its records were read.
    private readonly bool[] _following = new bool[Partitioning.PartitionCount];
    private readonly long?[] _delivered = new long?[Partitioning.PartitionCount];
    private readonly HashSet<int> _behind = [];

    private Task _loop = Task.CompletedTask;
    private Task _reader = Task.CompletedTask;
    private long? _position;
    private ITimer? _timer;
    private int _ticking;
    private int _disposed;

    private readonly IEventLogIdentity? _identity;
    private int _generation;

    public PartitionFollower(PartitionServices services, ILogConsumerFactory consumers, TimeSpan? pollInterval = null, IEventLogIdentity? identity = null)
    {
        _identity = identity;
        _generation = identity?.Generation(LogStream.Log) ?? 0;
        _services = services;
        _consumers = consumers;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _followers = [.. services.Subscribers.OfType<IPartitionFollower>()];
    }

    /// <summary>Starts with the partitions that do not run here.</summary>
    public void Start(IReadOnlyCollection<int> partitions)
    {
        _loop = Task.Run(RunAsync);
        Enqueue(() =>
        {
            Take(partitions);
            return Task.CompletedTask;
        });
        _reader = Task.Run(ReadAsync);
        _timer = _services.Time.CreateTimer(_ => Tick(), null, _services.Options.TickInterval, _services.Options.TickInterval);
    }

    /// <summary>Follows partitions that stopped running here.</summary>
    /// <param name="partitions">The partitions with the last sequence their worker handed out; <see langword="null"/>: as before they left.</param>
    public void Follow(IReadOnlyDictionary<int, long?> partitions)
    {
        if (partitions.Count == 0)
        {
            return;
        }

        Enqueue(async () =>
        {
            foreach (var (p, sequence) in partitions)
            {
                _delivered[p] = sequence ?? _delivered[p];
            }

            Take(partitions.Keys);
            try
            {
                await CatchUpAsync().ConfigureAwait(false);
            }
            catch (PipelineException ex)
            {
                RetryLater(ex);
            }
        });
    }

    /// <summary>
    /// Stops following partitions this node gained, after what the log has of them: a live view misses nothing between the last look at
    /// the log and the recovery. Completes when nothing of them is touched here any more.
    /// </summary>
    public Task LeaveAsync(IReadOnlyCollection<int> partitions)
    {
        if (partitions.Count == 0)
        {
            return Task.CompletedTask;
        }

        return Enqueue(async () =>
        {
            try
            {
                _behind.UnionWith(partitions.Where(p => _following[p] && _delivered[p] is not null));
                await CatchUpAsync().ConfigureAwait(false);
            }
            catch (PipelineException)
            {
                // The recovery reads the same log and decides.
            }
            finally
            {
                foreach (var p in partitions)
                {
                    _following[p] = false;
                    _behind.Remove(p);
                }
            }
        });
    }

    /// <summary>Runs work on a followed partition, in turn with its records.</summary>
    /// <returns><see langword="false"/> when the partition is not followed: the work did not run.</returns>
    public async Task<bool> TryPostAsync(int partition, Func<PartitionContext, ValueTask> work)
    {
        var ran = false;
        await Enqueue(async () =>
        {
            if (_following[partition])
            {
                ran = true;
                await work(Prepare(partition, false)).ConfigureAwait(false);
                _contexts[partition].TakeFollowUps();
            }
        }).ConfigureAwait(false);
        return ran;
    }

    /// <summary>Hands out the records of a followed partition that waited for the registry (spec PIP §7.6).</summary>
    /// <returns><see langword="false"/> when the partition is not followed.</returns>
    public async Task<bool> DeliverAsideAsync(int partition)
    {
        var ran = false;
        await Enqueue(() =>
        {
            if (_following[partition] && _services.Aside is { } aside)
            {
                ran = true;
                var (withPosition, without) = aside.Take(partition);
                var context = Prepare(partition, false);
                foreach (var follower in _followers)
                {
                    var records = follower.GetFollowedPosition(partition) is null ? without : withPosition;
                    if (records.Count > 0)
                    {
                        Guard(follower, records[0].Envelope.Id, () => follower.OnFollowed(context, records));
                    }
                }

                context.TakeFollowUps();
            }

            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return ran;
    }

    public async Task StopAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        if (_timer is not null)
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
        }

        _work.Writer.TryComplete();
        await _reader.ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await StopAsync().ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    /// <summary>Waits until everything asked so far is done (tests).</summary>
    internal Task IdleAsync() => Enqueue(() => Task.CompletedTask);

    /// <summary>One tick for all followed partitions; ticks that pass while one waits are left out.</summary>
    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        Enqueue(() =>
        {
            Volatile.Write(ref _ticking, 0);
            for (var p = 0; p < Partitioning.PartitionCount; p++)
            {
                if (_following[p] && !_behind.Contains(p))
                {
                    var context = Prepare(p, false);
                    foreach (var follower in _followers)
                    {
                        Guard(follower, Guid.Empty, () => follower.OnFollowedTick(context));
                    }

                    context.TakeFollowUps();
                }
            }

            return Task.CompletedTask;
        });
    }

    private void Take(IEnumerable<int> partitions)
    {
        foreach (var p in partitions)
        {
            _following[p] = true;
            _behind.Add(p);
        }
    }

    private Task Enqueue(Func<Task> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = _work.Writer.TryWrite(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
                done.TrySetResult();
            }
#pragma warning disable CA1031 // The one who asked gets the failure; the loop goes on.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.TrySetException(ex);
                _ = done.Task.Exception;
            }
        });
        return queued ? done.Task : Task.FromCanceled(new CancellationToken(true));
    }

    private async Task RunAsync()
    {
        await foreach (var work in _work.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            await work().ConfigureAwait(false);
        }
    }

    /// <summary>Follows the log and hands each batch to the loop, one at a time.</summary>
    private async Task ReadAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Enqueue(CatchUpAsync).ConfigureAwait(false);
                if (_identity is not null && _identity.Generation(LogStream.Log) is var now && now != _generation)
                {
                    await Enqueue(() => Replaced(now, _identity.ResumeFrom(LogStream.Log) - 1)).ConfigureAwait(false);
                }

                await foreach (var batch in _consumers.FollowAsync(LogStream.Log, [], _position + 1, MaxBatch, _pollInterval, _stop.Token).ConfigureAwait(false))
                {
                    if (_identity is not null && batch.Generation != _generation)
                    {
                        await Enqueue(() => Replaced(batch.Generation, batch.Position)).ConfigureAwait(false);
                    }

                    if (batch.Records.Count > 0)
                    {
                        await Enqueue(() => ApplyAsync(batch.Records)).ConfigureAwait(false);
                    }

                    _position = batch.Position;
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Whatever happened, this node must go on showing the other partitions.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PipelineLog.FollowingInterrupted(_services.Logger, ex);
                await Task.Delay(_retryDelay, _services.Time, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>The log is another stream: the positions of the followed partitions start again.</summary>
    private Task Replaced(int generation, long position)
    {
        _generation = generation;
        _position = position;
        for (var p = 0; p < Partitioning.PartitionCount; p++)
        {
            if (!_following[p])
            {
                _delivered[p] = null;
                continue;
            }

            _delivered[p] = position;
            foreach (var follower in _followers)
            {
                Guard(follower, Guid.Empty, () => follower.OnLogReplaced(p, position));
            }
        }

        return Task.CompletedTask;
    }

    private void RetryLater(Exception reason)
    {
        PipelineLog.FollowingInterrupted(_services.Logger, reason);
        _ = Task.Run(async () =>
        {
            await Task.Delay(_retryDelay, _services.Time, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _ = Enqueue(async () =>
            {
                try
                {
                    await CatchUpAsync().ConfigureAwait(false);
                }
                catch (PipelineException ex)
                {
                    RetryLater(ex);
                }
            });
        });
    }

    private async Task ApplyAsync(IReadOnlyList<LogRecord> records)
    {
        await CatchUpAsync().ConfigureAwait(false);
        foreach (var group in records.GroupBy(r => r.Envelope.P))
        {
            if (group.Key is >= 0 and < Partitioning.PartitionCount && _following[group.Key])
            {
                Deliver(group.Key, [.. group], false);
            }
        }
    }

    /// <summary>Reads what the partitions that are behind have not received, up to the present end of the log.</summary>
    private async Task CatchUpAsync()
    {
        if (_behind.Count == 0 && _position is not null)
        {
            return;
        }

        var end = await _services.Reader.GetLastSequenceAsync(_stop.Token).ConfigureAwait(false);
        _position ??= end;
        var partitions = _behind.ToHashSet();
        if (partitions.Count == 0)
        {
            return;
        }

        if (_services.Aside is { } aside)
        {
            await aside.CompareAsync(_stop.Token).ConfigureAwait(false);
        }

        var starting = partitions.Where(p => _delivered[p] is null).ToHashSet();
        var from = partitions.Min(p => _followers.Min(f => f.GetFollowedPosition(p)) is { } checkpoint
            ? Math.Min(checkpoint, _delivered[p] ?? end)
            : _delivered[p] ?? end) + 1;
        foreach (var p in starting)
        {
            _delivered[p] = end;
        }

        if (from <= end)
        {
            var pending = new Dictionary<int, List<LogRecord>>();
            await foreach (var record in _services.Reader.ReadPartitionsAsync(partitions, from, _stop.Token).ConfigureAwait(false))
            {
                if (record.Sequence > end)
                {
                    break;
                }

                var p = record.Envelope.P;
                var batch = pending.TryGetValue(p, out var known) ? known : pending[p] = [];
                batch.Add(record);
                if (batch.Count >= MaxBatch)
                {
                    pending.Remove(p);
                    Deliver(p, batch, starting.Contains(p));
                }
            }

            foreach (var (p, batch) in pending)
            {
                Deliver(p, batch, starting.Contains(p));
            }
        }

        foreach (var p in partitions)
        {
            _delivered[p] = Math.Max(_delivered[p] ?? 0, end);
        }

        _behind.ExceptWith(partitions);
        foreach (var follower in _followers)
        {
            Guard(follower, Guid.Empty, () => follower.OnFollowing(partitions));
        }
    }

    /// <summary>Hands records of a partition to each follower that has not received them.</summary>
    private void Deliver(int partition, List<LogRecord> records, bool recovering)
    {
        var delivered = _delivered[partition] ?? 0;
        var context = Prepare(partition, recovering);
        var last = records[^1].Sequence;
        context.CurrentSequence = last;
        if (!recovering && _services.Aside is { } aside)
        {
            // Read again: without what still waits. New: without what is of a device another node just created (spec PIP §7.6).
            var known = aside.Known(partition, records.FindAll(r => r.Sequence > delivered));
            records = [.. aside.Again(partition, records.FindAll(r => r.Sequence <= delivered)), .. known];
        }

        foreach (var follower in _followers)
        {
            var after = follower.GetFollowedPosition(partition) ?? delivered;
            var fresh = records.Count == 0 || records[0].Sequence > after ? records : [.. records.Where(r => r.Sequence > after)];
            if (fresh.Count > 0)
            {
                Guard(follower, fresh[0].Envelope.Id, () => follower.OnFollowed(context, fresh));
            }
        }

        context.TakeFollowUps();
        _delivered[partition] = Math.Max(delivered, last);
    }

    private PartitionContext Prepare(int partition, bool recovering)
    {
        var context = _contexts[partition];
        context.Now = _services.Time.GetUtcNow();
        context.IsRecovering = recovering;
        return context;
    }

    private void Guard(IPartitionFollower follower, Guid record, Action call)
    {
        try
        {
            call();
        }
#pragma warning disable CA1031 // One faulty module must not stop supervision (spec PIP §7.3).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            PipelineLog.SubscriberFailed(_services.Logger, ex, follower.Name, record);
            _services.Metrics.SubscriberFailed(follower.Name);
        }
    }
}
