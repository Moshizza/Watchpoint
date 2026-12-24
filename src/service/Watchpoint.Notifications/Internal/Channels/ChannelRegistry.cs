using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Channels;

/// <summary>Creates the channel of a configured instance (one factory per channel kind).</summary>
internal interface IChannelFactory
{
    ChannelKind Kind { get; }

    INotificationChannel Create(StoredChannel channel);
}

/// <summary>The right to use a channel until it is disposed: the channel is not disposed meanwhile, even when its instance is changed.</summary>
/// <param name="channel">The channel.</param>
/// <param name="release">Called once, when the user is done.</param>
internal sealed class ChannelLease(INotificationChannel channel, Action release) : IDisposable
{
    private Action? _release = release;

    public INotificationChannel Channel => channel;

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

/// <summary>
/// The live channel instances, created from the configuration and recreated when an instance changes. Any thread: concurrent users share one
/// channel, and a channel that was replaced is disposed when its last user is done (a send in progress ends normally).
/// </summary>
internal sealed class ChannelRegistry(IEnumerable<IChannelFactory> factories, NotificationConfigStore config)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _channels = new(StringComparer.Ordinal);
    private readonly Dictionary<ChannelKind, IChannelFactory> _factories = factories.ToDictionary(f => f.Kind);

    /// <summary>Gets the channel of an instance for one use, or <see langword="null"/> when it is unknown, disabled or its kind is not available.</summary>
    public async Task<ChannelLease?> LeaseAsync(string instance, CancellationToken ct)
    {
        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        if (!snapshot.Channels.TryGetValue(instance, out var stored) || !stored.Document.Enabled || !_factories.TryGetValue(stored.Document.Kind, out var factory))
        {
            return null;
        }

        Entry entry;
        IDisposable? unused = null;
        lock (_gate)
        {
            // A caller that read the configuration before a change does not bring the older version back.
            if (_channels.TryGetValue(instance, out var existing) && existing.Id == stored.Id && existing.Version >= stored.Version)
            {
                entry = existing;
            }
            else
            {
                entry = new Entry(stored.Id, stored.Version, factory.Create(stored));
                _channels[instance] = entry;
                if (existing is not null)
                {
                    existing.Replaced = true;
                    unused = existing.Users == 0 ? existing.Channel as IDisposable : null;
                }
            }

            entry.Users++;
        }

        unused?.Dispose();
        return new ChannelLease(entry.Channel, () => Release(entry));
    }

    private void Release(Entry entry)
    {
        bool last;
        lock (_gate)
        {
            last = --entry.Users == 0 && entry.Replaced;
        }

        if (last)
        {
            (entry.Channel as IDisposable)?.Dispose();
        }
    }

    /// <summary>Gets the instances that have a worker: enabled and of an available kind.</summary>
    public async Task<IReadOnlyList<string>> InstancesAsync(CancellationToken ct)
    {
        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        return [.. snapshot.Channels.Values.Where(c => c.Document.Enabled && _factories.ContainsKey(c.Document.Kind)).Select(c => c.Document.InstanceId)];
    }

    private sealed class Entry(Guid id, long version, INotificationChannel channel)
    {
        public Guid Id => id;

        public long Version => version;

        public INotificationChannel Channel => channel;

        // Both under the gate.
        public int Users { get; set; }

        public bool Replaced { get; set; }
    }
}
