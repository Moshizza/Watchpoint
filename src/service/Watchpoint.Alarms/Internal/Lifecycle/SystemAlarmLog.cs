using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>What became of a record of a system alarm.</summary>
internal enum SystemRecordEnd
{
    /// <summary>It is in the stream.</summary>
    Written,

    /// <summary>Its partition went to another node before it was written.</summary>
    Dropped,

    /// <summary>The log refused it for good.</summary>
    Refused,
}

/// <summary>Where the records of system alarms (no device) are written: they cannot be follow-up records of a device partition, so they go to the global system stream (<c>WP_SYS</c>, <c>p = 0</c>).</summary>
internal interface ISystemAlarmLog
{
    /// <summary>Queues a record for the system stream (written in order, retried while the log does not answer).</summary>
    /// <param name="partition">The partition of the alarm: when this node loses it before the record is written, the record is dropped.</param>
    /// <param name="record">The record.</param>
    void Append(int partition, LogEnvelope record);

    /// <summary>Whether this process wrote the record (its state is already applied).</summary>
    /// <param name="id">The record id.</param>
    /// <returns>Whether it was written here.</returns>
    bool WroteHere(Guid id);

    /// <summary>Whether this process wrote the record and knows that it is in the stream.</summary>
    /// <param name="id">The record id.</param>
    /// <returns>Whether it is.</returns>
    bool IsWritten(Guid id) => WroteHere(id);

    /// <summary>Waits until a record appended here is in the stream.</summary>
    /// <param name="id">The record id.</param>
    /// <returns>Whether it is; <see langword="false"/> when it was dropped or refused.</returns>
    Task<bool> WhenWrittenAsync(Guid id) => Task.FromResult(true);

    /// <summary>Sets what is told about each record in turn: what became of it.</summary>
    Func<int, LogEnvelope, SystemRecordEnd, Task>? Settled
    {
        set { }
    }

    /// <summary>A stored snapshot replaced the state of a partition: a replay must apply the records written here since that snapshot.</summary>
    /// <param name="partition">The partition.</param>
    void Forget(int partition);
}

/// <summary><see cref="ISystemAlarmLog"/> over the event log writer: records are queued in order and written by a background drain that retries while the log does not answer.
/// A record the log refuses for good is given up, so that the ones after it are written.
/// In a cluster a record is written only under the lease of its partition it was made under: the next owner has handled the event itself, and a late record would undo what it did since.</summary>
/// <param name="writer">The writer.</param>
/// <param name="ownership">The partitions of this node; every one without a cluster.</param>
/// <param name="logger">The logger.</param>
internal sealed class GlobalSystemAlarmLog(IEventLogWriter writer, IWorkOwnership? ownership = null, ILogger<GlobalSystemAlarmLog>? logger = null) : BackgroundService, ISystemAlarmLog
{
    private const int Remembered = 10_000;

    private readonly ConcurrentDictionary<Guid, (int Partition, bool Done)> _written = new();
    private readonly ConcurrentQueue<Guid> _order = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<bool>> _awaited = new();
    private readonly IWorkOwnership _ownership = ownership ?? new SingleNodeWorkOwnership();
    private readonly ILogger _logger = logger ?? NullLogger<GlobalSystemAlarmLog>.Instance;
    private readonly Channel<(int Partition, ulong? Fence, LogEnvelope Record)> _queue = Channel.CreateUnbounded<(int, ulong?, LogEnvelope)>(new UnboundedChannelOptions { SingleReader = true });

    /// <inheritdoc />
    public void Append(int partition, LogEnvelope record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _written[record.Id] = (partition, false);
        _order.Enqueue(record.Id);
        while (_order.Count > Remembered && _order.TryDequeue(out var old))
        {
            _written.TryRemove(old, out _);
        }

        _queue.Writer.TryWrite((partition, _ownership.PartitionFence(partition), record));
    }

    /// <inheritdoc />
    public Func<int, LogEnvelope, SystemRecordEnd, Task>? Settled { private get; set; }

    /// <inheritdoc />
    public bool WroteHere(Guid id) => _written.ContainsKey(id);

    /// <inheritdoc />
    public bool IsWritten(Guid id) => _written.TryGetValue(id, out var written) && written.Done;

    /// <inheritdoc />
    public Task<bool> WhenWrittenAsync(Guid id)
    {
        var awaited = _awaited.GetOrAdd(id, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_written.TryGetValue(id, out var written) || written.Done)
        {
            // Settled before somebody waited.
            Tell(id, written.Done);
        }

        return awaited.Task;
    }

    /// <inheritdoc />
    public void Forget(int partition)
    {
        foreach (var (id, _) in _written.Where(w => w.Value.Partition == partition))
        {
            _written.TryRemove(id, out _);
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var (partition, fence, record) in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                for (var unexpected = 0; ;)
                {
                    if (!_ownership.OwnsPartition(partition) || _ownership.PartitionFence(partition) != fence)
                    {
                        // Not written here after all: a replay must apply the record of the next owner, which has the same id.
                        _written.TryRemove(record.Id, out _);
                        AlarmsLog.SystemRecordDropped(_logger, record.Id, record.Kind, partition);
                        await SettleAsync(partition, record, SystemRecordEnd.Dropped).ConfigureAwait(false);
                        break;
                    }

                    try
                    {
                        await writer.AppendGlobalAsync(LogStream.Sys, record, stoppingToken).ConfigureAwait(false);
                        _written.TryUpdate(record.Id, (partition, true), (partition, false));
                        await SettleAsync(partition, record, SystemRecordEnd.Written).ConfigureAwait(false);
                        break;
                    }
                    catch (PipelineException ex) when (!PipelineErrors.IsPassing(ex.Error))
                    {
                        _written.TryRemove(record.Id, out _);
                        AlarmsLog.SystemRecordRefused(_logger, record.Id, record.Kind, ex.Error.Code.Value);
                        await SettleAsync(partition, record, SystemRecordEnd.Refused).ConfigureAwait(false);
                        break;
                    }
                    catch (PipelineException)
                    {
                        // The writer says every few seconds that the log does not answer (log 1602). If the partition is going, the check above drops the record.
                        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                    }
#pragma warning disable CA1031 // Whatever it is, it must not end the loop: no system alarm of this node would be written until a restart.
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
#pragma warning restore CA1031
                    {
                        if (unexpected++ % 60 == 0)
                        {
                            AlarmsLog.SystemRecordWaits(_logger, record.Id, record.Kind, ex); // at once, then about every minute
                        }

                        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                    }
                }
            }
        }
#pragma warning disable CA1031 // The service stops: what the writer throws then says nothing.
        catch (Exception) when (stoppingToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
        }
    }

    private void Tell(Guid id, bool written)
    {
        if (_awaited.TryRemove(id, out var awaited))
        {
            awaited.TrySetResult(written);
        }
    }

    private async Task SettleAsync(int partition, LogEnvelope record, SystemRecordEnd end)
    {
        Tell(record.Id, end == SystemRecordEnd.Written);
        try
        {
            await (Settled?.Invoke(partition, record, end) ?? Task.CompletedTask).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // It only shows: the records after this one must be written.
        catch (Exception)
#pragma warning restore CA1031
        {
            // The pipeline stops.
        }
    }
}
