using System.Collections.Concurrent;
using Watchpoint.Pipeline.Internal.Ingest;

namespace Watchpoint.Pipeline.Tests.Fakes;

/// <summary>The network between the nodes of a test cluster: a request goes to the node that listens for the partition.</summary>
internal sealed class InMemoryObservationTransport(TimeProvider time) : IObservationTransport
{
    private readonly ConcurrentDictionary<int, Func<ReadOnlyMemory<byte>, Task<byte[]>>> _listeners = new();

    private readonly Dictionary<Guid, int> _open = [];

    /// <summary>The requests sent, with their partition.</summary>
    public ConcurrentQueue<(int Partition, ForwardedRequest Request)> Requests { get; } = new();

    /// <summary>When it returns true, the request is handled but its answer is lost.</summary>
    public Func<ForwardedRequest, bool>? LoseAnswer { get; set; }

    /// <summary>When set, a request is handled but nothing comes back until its timeout.</summary>
    public bool Silent { get; set; }

    /// <summary>The most requests of one lane that were open at the same time.</summary>
    public int MostAtOnce { get; private set; }

    /// <summary>When set, a request waits for it before it arrives.</summary>
    public Task? OnTheWay { get; set; }

    /// <summary>When set, a request that reached the listener of a node waits for it there.</summary>
    public Task? AtTheNode { get; set; }

    /// <summary>The answer of a node to the last request that arrived.</summary>
    public Task<byte[]>? Answer { get; private set; }

    public bool Listens(int partition) => _listeners.ContainsKey(partition);

    public async Task<byte[]> RequestAsync(int partition, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct)
    {
        var read = ForwardedObservations.ReadRequest(request);
        Requests.Enqueue((partition, read));
        if (OnTheWay is { } way)
        {
            await way.WaitAsync(ct);
        }

        if (!_listeners.TryGetValue(partition, out var handler))
        {
            throw new NoOwnerException("nobody listens");
        }

        Count(read.Lane, 1);
        try
        {
            if (AtTheNode is { } node)
            {
                await node;
            }

            var answer = handler(request);
            Answer = answer;
            if (Silent)
            {
                await Task.Delay(timeout, time, ct);
                throw new TimeoutException("no answer");
            }

            if (LoseAnswer?.Invoke(read) == true)
            {
                await answer.WaitAsync(ct);
                throw new TimeoutException("the answer is lost");
            }

            return await answer.WaitAsync(timeout, time, ct);
        }
        finally
        {
            Count(read.Lane, -1);
        }
    }

    public Task<IAsyncDisposable> ListenAsync(int partition, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct)
    {
        _listeners[partition] = handler;
        return Task.FromResult<IAsyncDisposable>(new Subscription(() => _listeners.TryRemove(new(partition, handler))));
    }

    private void Count(Guid lane, int change)
    {
        lock (_open)
        {
            var open = _open[lane] = _open.GetValueOrDefault(lane) + change;
            MostAtOnce = Math.Max(MostAtOnce, open);
        }
    }

    private sealed class Subscription(Action end) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            end();
            return ValueTask.CompletedTask;
        }
    }
}
