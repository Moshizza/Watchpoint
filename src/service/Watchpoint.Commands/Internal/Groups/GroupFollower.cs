using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Commands.Internal.Groups;

/// <summary>
/// Reads the group records of <c>WP_SYS</c> for the <see cref="GroupCommandCoordinator"/> (spec CMD §8.1, §10): at the start those of the
/// groups that are still of interest, then, in a cluster, what the other nodes write. A single node wrote the rest itself and stops there.
/// The owner of partition 0 writes the progress and the end of the groups, once it has read everything the owner before it wrote.
/// </summary>
internal sealed class GroupFollower : BackgroundService
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private const int WriterPartition = 0;

    private static readonly string[] _kinds = [CommandGroupRecordKinds.Requested, CommandGroupRecordKinds.Progress, CommandGroupRecordKinds.Completed];
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(500);

    private readonly GroupCommandCoordinator _groups;
    private readonly ILogConsumerFactory _consumers;
    private readonly IEventLogReader _reader;
    private readonly ILogRecordTypeRegistry _registry;
    private readonly TimeProvider _time;
    private readonly ILogger<GroupFollower> _logger;
    private readonly IWorkOwnership? _ownership;
    private readonly IEventLogIdentity? _identity;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _round;
    private long? _position;
    private int _generation;

    public GroupFollower(GroupCommandCoordinator groups, CommandProcessor processor, ILogConsumerFactory consumers, IEventLogReader reader, ILogRecordTypeRegistry registry,
        TimeProvider time, ILogger<GroupFollower> logger, IWorkOwnership? ownership = null, IEventLogIdentity? identity = null)
    {
        _groups = groups;
        _consumers = consumers;
        _reader = reader;
        _registry = registry;
        _time = time;
        _logger = logger;
        _ownership = ownership;
        _identity = identity;

        // Before the partitions are recovered: their commands tell the groups their children.
        processor.GroupSink = groups;
    }

    private bool IsWriter => _ownership?.OwnsPartition(WriterPartition) ?? true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_ownership is not null)
        {
            _ownership.Changed += OnOwnershipChanged;
        }

        try
        {
            _generation = _identity?.Generation(LogStream.Sys) ?? 0;
            while (!await RoundAsync(stoppingToken).ConfigureAwait(false))
            {
                stoppingToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Node stopping.
        }
        finally
        {
            if (_ownership is not null)
            {
                _ownership.Changed -= OnOwnershipChanged;
            }
        }
    }

    /// <summary>Follows until this node becomes the writer or the log does not answer.</summary>
    /// <returns>Whether nothing is left to follow.</returns>
    private async Task<bool> RoundAsync(CancellationToken stoppingToken)
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        lock (_gate)
        {
            _round = round;
        }

        try
        {
            return await FollowAsync(round.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            return false; // this node owns partition 0 now
        }
        catch (Exception ex) when (ex is PipelineException or InvalidOperationException)
        {
            CommandsLog.GroupsNotFollowed(_logger, ex);
            await Task.Delay(RetryDelay, _time, stoppingToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                _round = null;
            }
        }
    }

    private async Task<bool> FollowAsync(CancellationToken ct)
    {
        var alone = _ownership is not { IsClustered: true };
        if (_identity?.Generation(LogStream.Sys) is { } now && now != _generation)
        {
            // Replaced while nothing was followed: the position is one of the earlier stream.
            _generation = now;
            _position = _position is null ? null : _identity.ResumeFrom(LogStream.Sys) - 1;
        }

        // Read before the first record is: what comes after this end is written by this node, or by the one before it at its very end.
        // Nobody takes a group meanwhile, so a quiet cluster is not waited for (spec PIP §5.4).
        var writer = IsWriter;
        var last = writer ? (await _reader.GetRecoveryEndAsync(LogStream.Sys, ct).ConfigureAwait(false))?.LastSequence : null;
        long? end = writer ? last ?? 0 : null;
        var since = _time.GetUtcNow() - GroupCommandCoordinator.Kept;
        if (_position is null)
        {
            var first = last is { } known
                ? await _reader.FindSequenceAsync(LogStream.Sys, null, since, known, ct).ConfigureAwait(false)
                : await _reader.FindSequenceAsync(LogStream.Sys, null, since, ct).ConfigureAwait(false);
            _position = (first ?? 1) - 1;
        }

        await foreach (var batch in _consumers.FollowAsync(LogStream.Sys, _kinds, _position + 1, 500, _pollInterval, ct).ConfigureAwait(false))
        {
            foreach (var record in batch.Records.Where(_registry.CanRead))
            {
                Apply(record);
            }

            _position = batch.Position;
            _generation = batch.Generation;
            if (end is not null && batch.Position >= end)
            {
                end = null;
                _groups.Write(true);
                if (alone)
                {
                    return true;
                }

                if (!IsWriter)
                {
                    _groups.Write(false); // lost while it was reading
                }
            }
        }

        return false;
    }

    /// <summary>A record that cannot be read is left out: it would fail again at every attempt and hold back the ones after it.</summary>
    private void Apply(LogRecord record)
    {
        try
        {
            _groups.Apply(record);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            CommandsLog.GroupRecordUnreadable(_logger, ex, record.Envelope.Kind, record.Sequence);
        }
    }

    private void OnOwnershipChanged(WorkOwnershipChange change)
    {
        if (change.Work != OwnedWork.OfPartition(WriterPartition))
        {
            return;
        }

        if (!change.Gained)
        {
            _groups.Write(false);
            return;
        }

        lock (_gate)
        {
            // The continuations run on the thread pool: this is the ownership loop.
            _ = _round?.CancelAsync();
        }
    }
}
