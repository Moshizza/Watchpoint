using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Channels.Push;

/// <summary>A channel that takes several messages in one call, so that a slow one does not hold up those behind it.</summary>
internal interface IChannelOfMany : INotificationChannel
{
    /// <summary>Delivers messages.</summary>
    /// <param name="messages">The messages.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome of each, in the same order.</returns>
    Task<IReadOnlyList<DeliveryResult>> SendManyAsync(IReadOnlyList<ChannelMessage> messages, CancellationToken ct);
}

/// <summary>Creates the channel of mobile push.</summary>
internal sealed class PushChannelFactory(PushSender sender) : IChannelFactory
{
    public ChannelKind Kind => ChannelKind.Push;

    public INotificationChannel Create(StoredChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return new PushChannel(channel.Document.InstanceId, channel.Document.Push?.Detailed == true, sender);
    }
}

/// <summary>Mobile push (spec PSH §4): the address is the user, and the message goes to all their phones.</summary>
internal sealed class PushChannel(string instance, bool detailed, PushSender sender) : IChannelOfMany
{
    public ChannelKind Kind => ChannelKind.Push;

    public string InstanceId => instance;

    public async ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct) => (await SendManyAsync([message], ct).ConfigureAwait(false))[0];

    public Task<IReadOnlyList<DeliveryResult>> SendManyAsync(IReadOnlyList<ChannelMessage> messages, CancellationToken ct) => sender.SendAsync(messages, detailed, ct);

    public async ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct)
    {
        var result = await SendAsync(new ChannelMessage(Guid.CreateVersion7(), address, address, "Watchpoint", "Test message from Watchpoint.", null, "en", NotificationPriority.Normal), ct).ConfigureAwait(false);
        return new ChannelTestResult(result.Outcome == DeliveryOutcome.Sent, result.Error);
    }
}
