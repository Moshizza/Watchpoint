using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>
/// What an isolated host has not sent yet (IHO §5.3), in the order it was reported. No first state and no event is lost to a
/// number of reports: from <c>fullAt</c> waiting items on, a property value replaces the one that already waits for the same
/// property, in its place, as the node's sink does (IRT §8). Only <c>maxBytes</c> drops something: the oldest property value
/// first, then health, then events and inventories, each time from the instance that holds the most. Not thread-safe.
/// </summary>
internal sealed class ReportQueue(int fullAt, long maxBytes)
{
    /// <summary>What a waiting item takes beside twice its size on the wire: its objects and its places in the queue.</summary>
    public const int ItemOverhead = 640;

    private readonly LinkedList<Entry> _order = new();
    private readonly Dictionary<string, Held> _instances = new(StringComparer.Ordinal);

    // The newest waiting value of each property; only while the queue is full.
    private Dictionary<PropertyKey, LinkedListNode<Entry>>? _latest;

    private enum Kind
    {
        Property,
        Health,
        Event,
    }

    /// <summary>Gets the waiting items.</summary>
    public int Count => _order.Count;

    /// <summary>Gets about how much memory the waiting items take.</summary>
    public long Bytes { get; private set; }

    /// <summary>Gets the ordinal of the first waiting item, or <see langword="null"/>.</summary>
    public long? FirstOrdinal => _order.First?.Value.Ordinal;

    /// <summary>Adds an item.</summary>
    /// <param name="ordinal">Its place among everything reported.</param>
    /// <param name="item">The item.</param>
    /// <param name="lost">Told the instance of each item dropped for it.</param>
    public void Add(long ordinal, Observation item, Action<string> lost)
    {
        var entry = new Entry(ordinal, item, SizeOf(item));
        if (!Replace(entry))
        {
            var held = CollectionsMarshal.GetValueRefOrAddDefault(_instances, item.InstanceId, out _) ??= new Held();
            var node = _order.AddLast(entry);
            held.Of(KindOf(item)).Enqueue(node);
            held.Bytes += entry.Size;
            Bytes += entry.Size;
            if (_latest is not null && KeyOf(item) is { } key)
            {
                _latest[key] = node;
            }
        }

        // The last one stays, however large it is: something always goes to the node and says what was lost.
        while (Bytes > maxBytes && _order.Count > 1)
        {
            lost(DropOne());
        }
    }

    /// <summary>Takes the first waiting item.</summary>
    /// <param name="item">The item.</param>
    /// <returns><see langword="false"/> when nothing waits.</returns>
    public bool TryTake([NotNullWhen(true)] out Observation? item)
    {
        if (_order.First is not { } first)
        {
            item = null;
            return false;
        }

        item = first.Value.Item;
        Remove(_instances[item.InstanceId], KindOf(item));
        if (_order.Count <= fullAt / 2)
        {
            _latest = null;
        }

        return true;
    }

    /// <summary>Forgets everything.</summary>
    public void Clear()
    {
        _order.Clear();
        _instances.Clear();
        _latest = null;
        Bytes = 0;
    }

    private bool Replace(Entry entry)
    {
        if (_latest is null)
        {
            if (_order.Count < fullAt)
            {
                return false;
            }

            _latest = [];
            for (var node = _order.First; node is not null; node = node.Next)
            {
                if (KeyOf(node.Value.Item) is { } waiting)
                {
                    _latest[waiting] = node;
                }
            }
        }

        if (KeyOf(entry.Item) is not { } key || !_latest.TryGetValue(key, out var place))
        {
            return false;
        }

        var change = entry.Size - place.Value.Size;
        place.Value = entry with { Ordinal = place.Value.Ordinal };
        _instances[entry.Item.InstanceId].Bytes += change;
        Bytes += change;
        return true;
    }

    private string DropOne()
    {
        foreach (var kind in (ReadOnlySpan<Kind>)[Kind.Property, Kind.Health, Kind.Event])
        {
            (string Instance, Held Held)? most = null;
            foreach (var (instance, held) in _instances)
            {
                if (held.Of(kind).Count > 0 && held.Bytes > (most?.Held.Bytes ?? 0))
                {
                    most = (instance, held);
                }
            }

            if (most is { } from)
            {
                Remove(from.Held, kind);
                return from.Instance;
            }
        }

        throw new InvalidOperationException("Nothing waits.");
    }

    /// <summary>Removes the first item of a kind of an instance.</summary>
    private void Remove(Held held, Kind kind)
    {
        var node = held.Of(kind).Dequeue();
        var entry = node.Value;
        _order.Remove(node);
        held.Bytes -= entry.Size;
        Bytes -= entry.Size;
        if (_latest is not null && KeyOf(entry.Item) is { } key && _latest.TryGetValue(key, out var latest) && latest == node)
        {
            _latest.Remove(key);
        }

        if (held.IsEmpty)
        {
            _instances.Remove(entry.Item.InstanceId);
        }
    }

    private static long SizeOf(Observation item) => ItemOverhead + (2L * item.CalculateSize());

    private static Kind KindOf(Observation item) => item.BodyCase switch
    {
        Observation.BodyOneofCase.Property or Observation.BodyOneofCase.ServerProperty => Kind.Property,
        Observation.BodyOneofCase.DeviceHealth or Observation.BodyOneofCase.ServerHealth => Kind.Health,
        _ => Kind.Event,
    };

    private static PropertyKey? KeyOf(Observation item) => item.BodyCase switch
    {
        Observation.BodyOneofCase.Property when item.Target() is { } target => new(item.InstanceId, target.Server, target.Device, item.Property.Path),
        Observation.BodyOneofCase.ServerProperty when item.Target() is { } target => new(item.InstanceId, target.Server, null, item.ServerProperty.Path),
        _ => null,
    };

    private readonly record struct PropertyKey(string Instance, string Server, string? Device, string Path);

    private readonly record struct Entry(long Ordinal, Observation Item, long Size);

    /// <summary>What waits of one instance, by kind and in order.</summary>
    private sealed class Held
    {
        private readonly Queue<LinkedListNode<Entry>>[] _kinds = [new(), new(), new()];

        public long Bytes { get; set; }

        public bool IsEmpty => _kinds.All(k => k.Count == 0);

        public Queue<LinkedListNode<Entry>> Of(Kind kind) => _kinds[(int)kind];
    }
}
