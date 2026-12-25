using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Partitions;

namespace Watchpoint.Pipeline.Internal.Ingest;

/// <summary>Listens for the requests of the other nodes about exactly the partitions that run on this node (spec PIP §8.1, §8.3).</summary>
internal sealed class PartitionListeners : IAsyncDisposable
{
    private static readonly TimeSpan _retry = TimeSpan.FromSeconds(1);

    private readonly PartitionRouter _router;
    private readonly IPartitionRequests _requests;
    private readonly Func<int, ReadOnlyMemory<byte>, Task<byte[]>> _handler;
    private readonly Action? _changed;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly IAsyncDisposable?[] _listeners = new IAsyncDisposable?[Partitioning.PartitionCount];
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _disposed;

    /// <param name="router">The partitions of this node.</param>
    /// <param name="requests">The way between the nodes.</param>
    /// <param name="handler">Answers a request about a partition.</param>
    /// <param name="changed">Called after the partitions of this node changed.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public PartitionListeners(PartitionRouter router, IPartitionRequests requests, Func<int, ReadOnlyMemory<byte>, Task<byte[]>> handler, Action? changed,
        TimeProvider time, ILogger logger)
    {
        _router = router;
        _requests = requests;
        _handler = handler;
        _changed = changed;
        _time = time;
        _logger = logger;
        _router.RunningChanged += OnRunningChanged;
        _signal.Writer.TryWrite(true);
        _loop = Task.Run(ListenAsync);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _router.RunningChanged -= OnRunningChanged;
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        foreach (var listener in _listeners)
        {
            if (listener is not null)
            {
                await listener.DisposeAsync().ConfigureAwait(false);
            }
        }

        _stop.Dispose();
    }

    private void OnRunningChanged(int partition) => _signal.Writer.TryWrite(true);

    /// <summary>Listens for exactly the partitions that run here.</summary>
    private async Task ListenAsync()
    {
        try
        {
            while (await _signal.Reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                _signal.Reader.TryRead(out _);
                var failed = false;
                for (var p = 0; p < _listeners.Length; p++)
                {
                    var partition = p;
                    if (_router.RunningWorker(p) is null)
                    {
                        if (_listeners[p] is { } listener)
                        {
                            _listeners[p] = null;
                            await listener.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    else if (_listeners[p] is null)
                    {
                        try
                        {
                            _listeners[p] = await _requests.ListenAsync(p, message => _handler(partition, message), _stop.Token).ConfigureAwait(false);
                        }
#pragma warning disable CA1031 // Without a listener the other nodes wait: try until it works.
                        catch (Exception ex) when (!_stop.IsCancellationRequested)
#pragma warning restore CA1031
                        {
                            PipelineLog.ListenFailed(_logger, p, ex.Message);
                            failed = true;
                            break;
                        }
                    }
                }

                _changed?.Invoke();
                if (failed)
                {
                    await Task.Delay(_retry, _time, _stop.Token).ConfigureAwait(false);
                    _signal.Writer.TryWrite(true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}
