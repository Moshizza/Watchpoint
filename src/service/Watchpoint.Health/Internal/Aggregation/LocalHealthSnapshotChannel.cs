using Watchpoint.Health.Contracts;

namespace Watchpoint.Health.Internal.Aggregation;

/// <summary>The in-process channel of a single node: what is published is delivered to the local subscribers.</summary>
internal sealed class LocalHealthSnapshotChannel : IHealthSnapshotChannel
{
    private readonly Lock _gate = new();
    private Action<NodeHealthSnapshot>[] _handlers = [];

    public ValueTask PublishAsync(NodeHealthSnapshot snapshot, CancellationToken ct)
    {
        foreach (var handler in Volatile.Read(ref _handlers))
        {
            handler(snapshot);
        }

        return ValueTask.CompletedTask;
    }

    public IDisposable Subscribe(Action<NodeHealthSnapshot> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
        {
            _handlers = [.. _handlers, handler];
        }

        return new Unsubscriber(this, handler);
    }

    private void Remove(Action<NodeHealthSnapshot> handler)
    {
        lock (_gate)
        {
            _handlers = [.. _handlers.Where(h => h != handler)];
        }
    }

    private sealed class Unsubscriber(LocalHealthSnapshotChannel channel, Action<NodeHealthSnapshot> handler) : IDisposable
    {
        public void Dispose() => channel.Remove(handler);
    }
}
