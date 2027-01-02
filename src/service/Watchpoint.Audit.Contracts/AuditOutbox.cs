using System.Threading.Channels;

namespace Watchpoint.Audit.Contracts;

/// <summary>
/// Hands audit records to the sink without making the caller wait: partition workers put them in a queue, one task writes them in order and tries again until
/// the audit takes each.
/// </summary>
public sealed class AuditOutbox : IAsyncDisposable
{
    private static readonly TimeSpan _firstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _lastRetry = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time;
    private readonly Action<Exception> _failed;
    private readonly Action<string, long> _gone;
    private readonly Channel<(AuditRecord Record, DateTimeOffset At)> _queue;
    private readonly CancellationTokenSource _closing = new();
    private readonly Task _loop;
    private long _writingSince;
    private int _waiting;
    private long _lost;
    private int _disposed;

    /// <summary>Makes the queue and starts to write.</summary>
    /// <param name="sink">The audit; <see langword="null"/>: nothing is kept.</param>
    /// <param name="time">The clock.</param>
    /// <param name="failed">Hears of each attempt that failed.</param>
    /// <param name="lost">Hears of a lost record: its action, and how many are lost since the start. Not of each, when there are many.</param>
    /// <param name="capacity">The records that may wait; more are lost.</param>
    public AuditOutbox(IAuditSink? sink, TimeProvider time, Action<Exception> failed, Action<string, long> lost, int capacity = 10_000)
    {
        _time = time;
        _failed = failed;
        _gone = lost;
        IsActive = sink is not null;
        _queue = Channel.CreateBounded<(AuditRecord, DateTimeOffset)>(new BoundedChannelOptions(capacity) { SingleReader = true });
        _loop = sink is null ? Task.CompletedTask : Task.Run(() => WriteAllAsync(sink));
    }

    /// <summary>Gets a value indicating whether there is an audit.</summary>
    public bool IsActive { get; }

    /// <summary>Gets how many records wait, the one that is being written included.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Gets since when the oldest waits.</summary>
    public DateTimeOffset? WaitingSince => Interlocked.Read(ref _writingSince) is var since and not 0 ? new DateTimeOffset(since, TimeSpan.Zero) : null;

    /// <summary>Gets how many are lost since the start.</summary>
    public long Lost => Interlocked.Read(ref _lost);

    /// <summary>Reads all three at once.</summary>
    /// <returns>The backlog.</returns>
    public AuditQueueBacklog Read() => new(Waiting, WaitingSince, Lost);

    /// <summary>Puts a record in the queue.</summary>
    /// <param name="record">The record.</param>
    public void Add(AuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsActive)
        {
            return;
        }

        // Counted before it is there: between the queue and the writer it is in neither.
        Interlocked.Increment(ref _waiting);
        if (!_queue.Writer.TryWrite((record, _time.GetUtcNow())))
        {
            Interlocked.Decrement(ref _waiting);
            Lose(record.Action.Value);
        }
    }

    /// <summary>A record could not even be made.</summary>
    /// <param name="exception">Why.</param>
    public void NotMade(Exception exception)
    {
        Interlocked.Increment(ref _lost);
        _failed(exception);
    }

    /// <summary>Writes what waits, trying each once more, and ends.</summary>
    /// <returns>When it is done.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _queue.Writer.TryComplete();
        await _closing.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _closing.Dispose();
    }

    private void Lose(string action)
    {
        var lost = Interlocked.Increment(ref _lost);
        if (lost % 1_000 == 1)
        {
            _gone(action, lost);
        }
    }

    private async Task WriteAllAsync(IAuditSink sink)
    {
        await foreach (var (record, at) in _queue.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            Interlocked.Exchange(ref _writingSince, at.UtcTicks);
            await WriteAsync(sink, record).ConfigureAwait(false);
            Interlocked.Exchange(ref _writingSince, 0);
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>Tries until the audit takes the record; when the service stops, once more.</summary>
    private async Task WriteAsync(IAuditSink sink, AuditRecord record)
    {
        for (var delay = _firstRetry; ; delay = delay * 2 < _lastRetry ? delay * 2 : _lastRetry)
        {
            try
            {
                await sink.WriteAsync(record, CancellationToken.None).ConfigureAwait(false);
                return;
            }
#pragma warning disable CA1031 // whatever goes wrong there, the record is tried again
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (_closing.IsCancellationRequested)
                {
                    Lose(record.Action.Value);
                    return;
                }

                _failed(ex);
            }

            await Task.Delay(delay, _time, _closing.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
