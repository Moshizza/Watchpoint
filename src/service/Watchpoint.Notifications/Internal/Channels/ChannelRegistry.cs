using System.Collections.Concurrent;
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

/// <summary>The live channel instances, created from the configuration and recreated when an instance's version changes.</summary>
internal sealed class ChannelRegistry(IEnumerable<IChannelFactory> factories, NotificationConfigStore config)
{
    private readonly ConcurrentDictionary<string, (long Version, INotificationChannel Channel)> _channels = new(StringComparer.Ordinal);
    private readonly Dictionary<ChannelKind, IChannelFactory> _factories = factories.ToDictionary(f => f.Kind);

    /// <summary>Gets the channel of an instance, or <see langword="null"/> when it is unknown, disabled or its kind is not available.</summary>
    public async Task<INotificationChannel?> GetAsync(string instance, CancellationToken ct)
    {
        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        if (!snapshot.Channels.TryGetValue(instance, out var stored) || !stored.Document.Enabled || !_factories.TryGetValue(stored.Document.Kind, out var factory))
        {
            return null;
        }

        if (_channels.TryGetValue(instance, out var existing) && existing.Version == stored.Version)
        {
            return existing.Channel;
        }

        var created = factory.Create(stored);
        var previous = _channels.GetValueOrDefault(instance).Channel;
        _channels[instance] = (stored.Version, created);
        (previous as IDisposable)?.Dispose();
        return created;
    }

    /// <summary>Gets the instances that have a worker: enabled and of an available kind.</summary>
    public async Task<IReadOnlyList<string>> InstancesAsync(CancellationToken ct)
    {
        var snapshot = await config.GetAsync(ct).ConfigureAwait(false);
        return [.. snapshot.Channels.Values.Where(c => c.Document.Enabled && _factories.ContainsKey(c.Document.Kind)).Select(c => c.Document.InstanceId)];
    }
}
