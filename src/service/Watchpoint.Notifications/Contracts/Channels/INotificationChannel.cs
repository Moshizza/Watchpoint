namespace Watchpoint.Notifications.Contracts.Channels;

/// <summary>A configured channel instance that delivers messages (spec NOT §7.1).</summary>
public interface INotificationChannel
{
    /// <summary>Gets the channel kind.</summary>
    ChannelKind Kind { get; }

    /// <summary>Gets the instance id, e.g. <c>email-default</c>.</summary>
    string InstanceId { get; }

    /// <summary>Delivers one message; never throws for delivery problems (they are outcomes).</summary>
    /// <param name="message">The message.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct);

    /// <summary>Sends a test message to an address.</summary>
    /// <param name="address">The address.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The result.</returns>
    ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct);
}
