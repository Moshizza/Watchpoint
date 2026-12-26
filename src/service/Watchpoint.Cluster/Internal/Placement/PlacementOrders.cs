using System.Text.Json;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Internal.Placement;

/// <summary>
/// What people ordered about the place of work (spec CLU §9–§10): the nodes to drain and the pins. One entry <c>orders</c> in <c>wp_placement</c>, written with
/// the revision that was read, so that two orders at once cannot both rely on what the other one changes. Orders stay until somebody takes them back.
/// </summary>
/// <param name="kv">The bucket <c>wp_placement</c>.</param>
/// <param name="settings">The settings.</param>
/// <param name="time">The clock.</param>
internal sealed class PlacementOrders(IClusterKv kv, ClusterSettings settings, TimeProvider time)
{
    private const string Entry = "orders";
    private const int Attempts = 5;

    private readonly Lock _gate = new();
    private volatile Stored _stored = new(new OrdersValue([], []), 0);
    private volatile bool _isRead;

    /// <summary>Raised when the orders changed or were read for the first time.</summary>
    public event Action? Changed;

    /// <summary>Gets a value indicating whether the orders were read: before that nobody knows whether this node is to be drained.</summary>
    public bool IsRead => _isRead;

    /// <summary>Gets the nodes to drain.</summary>
    public IReadOnlyList<DrainValue> Drains => _stored.Orders.Drains;

    /// <summary>Gets the pins.</summary>
    public IReadOnlyList<PinValue> Pins => _stored.Orders.Pins;

    /// <summary>Returns whether a node is to be drained.</summary>
    /// <param name="node">The node.</param>
    /// <returns><see langword="true"/> from the order on until it is taken back.</returns>
    public bool IsDrained(NodeId node) => _stored.Orders.Drains.Any(d => d.Node == node.Value);

    /// <summary>Finds the pin of a connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The pin, or <see langword="null"/>.</returns>
    public PinValue? PinOf(ConnectionId connection) => _stored.Orders.Pins.FirstOrDefault(p => p.Connection == connection.Value);

    /// <summary>Changes the orders.</summary>
    /// <param name="change">Makes the new orders of the present ones, the same ones when there is nothing to do, or refuses; called again when somebody else wrote.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether something was written, the refusal, or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result<bool>> ChangeAsync(Func<OrdersValue, Result<OrdersValue>> change, CancellationToken ct)
    {
        try
        {
            for (var attempt = 1; attempt <= Attempts; attempt++)
            {
                var read = _stored;
                var changed = change(read.Orders);
                if (!changed.TryGetValue(out var orders, out var refused))
                {
                    return refused;
                }

                if (ReferenceEquals(orders, read.Orders))
                {
                    return false;
                }

                var value = JsonSerializer.SerializeToUtf8Bytes(orders, ClusterJsonContext.Default.OrdersValue);
                try
                {
                    var revision = read.Revision == 0
                        ? await kv.CreateAsync(Entry, value, ct).ConfigureAwait(false)
                        : await kv.UpdateAsync(Entry, value, read.Revision, ct).ConfigureAwait(false);
                    Apply(new KvEntry(Entry, value, revision, false));
                    return true;
                }
                catch (KvConflictException)
                {
                    // Somebody else wrote. The replica that is asked may not know it yet either.
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt - 1)), time, ct).ConfigureAwait(false);
                    Apply(await kv.GetAsync(Entry, ct).ConfigureAwait(false));
                }
            }
        }
        catch (KvUnavailableException)
        {
        }

        return ClusterErrors.NoQuorum();
    }

    /// <summary>Reads the orders, then follows them until cancelled.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task FollowAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Read(await kv.GetAsync(Entry, ct).ConfigureAwait(false));
                await foreach (var entry in kv.WatchAsync(Entry, ct).ConfigureAwait(false))
                {
                    Apply(entry);
                }
            }
            catch (KvUnavailableException)
            {
                await Task.Delay(settings.RenewInterval, time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Takes the first read: with or without an entry, the orders are known now.</summary>
    /// <param name="entry">What was read.</param>
    internal void Read(KvEntry? entry)
    {
        Apply(entry);
        if (!_isRead)
        {
            _isRead = true;
            Changed?.Invoke();
        }
    }

    /// <summary>Applies an entry; an older one than known is ignored.</summary>
    /// <param name="entry">The entry.</param>
    internal void Apply(KvEntry? entry)
    {
        if (entry is null || entry.Key != Entry)
        {
            return;
        }

        var orders = new OrdersValue([], []);
        try
        {
            var value = entry.Deleted ? null : JsonSerializer.Deserialize(entry.Value.Span, ClusterJsonContext.Default.OrdersValue);
            orders = new OrdersValue(value?.Drains ?? [], value?.Pins ?? []);
        }
        catch (JsonException)
        {
            // Not readable: as if nothing were ordered, and the next order replaces it.
        }

        lock (_gate)
        {
            if (entry.Revision <= _stored.Revision)
            {
                return;
            }

            _stored = new Stored(orders, entry.Revision);
        }

        Changed?.Invoke();
    }

    private sealed record Stored(OrdersValue Orders, ulong Revision);
}
