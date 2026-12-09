using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>Where the records of system alarms (no device) are written: they cannot be follow-up records of a device partition, so they go to the global system stream (<c>WP_SYS</c>, <c>p = 0</c>).</summary>
internal interface ISystemAlarmLog
{
    /// <summary>Queues a record for the system stream (written in order, retried until it is durable).</summary>
    /// <param name="record">The record.</param>
    void Append(LogEnvelope record);

    /// <summary>Whether this process wrote the record (its state is already applied).</summary>
    /// <param name="id">The record id.</param>
    /// <returns>Whether it was written here.</returns>
    bool WroteHere(Guid id);
}

/// <summary><see cref="ISystemAlarmLog"/> over the event log writer: records are queued in order and written by a background drain that retries until the write succeeds.</summary>
/// <param name="writer">The writer.</param>
internal sealed class GlobalSystemAlarmLog(IEventLogWriter writer) : BackgroundService, ISystemAlarmLog
{
    private const int Remembered = 10_000;

    private readonly ConcurrentDictionary<Guid, bool> _written = new();
    private readonly ConcurrentQueue<Guid> _order = new();
    private readonly Channel<LogEnvelope> _queue = Channel.CreateUnbounded<LogEnvelope>(new UnboundedChannelOptions { SingleReader = true });

    /// <inheritdoc />
    public void Append(LogEnvelope record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _written[record.Id] = true;
        _order.Enqueue(record.Id);
        while (_order.Count > Remembered && _order.TryDequeue(out var old))
        {
            _written.TryRemove(old, out _);
        }

        _queue.Writer.TryWrite(record);
    }

    /// <inheritdoc />
    public bool WroteHere(Guid id) => _written.ContainsKey(id);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var record in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                while (true)
                {
                    try
                    {
                        await writer.AppendGlobalAsync(LogStream.Sys, record, stoppingToken).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex) when (ex is PipelineException or InvalidOperationException)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
