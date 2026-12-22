namespace Watchpoint.Notifications.Contracts.Channels;

/// <summary>How a delivery attempt ended.</summary>
public enum DeliveryOutcome
{
    /// <summary>Accepted by the server or provider.</summary>
    Sent,

    /// <summary>A temporary problem: retried.</summary>
    Transient,

    /// <summary>A permanent problem (invalid address, refused): failed at once.</summary>
    Permanent,
}

/// <summary>The outcome of one delivery attempt (spec NOT §7.1).</summary>
/// <param name="Outcome">The outcome.</param>
/// <param name="ProviderMessageId">The provider's message id.</param>
/// <param name="Error">The error, for failures.</param>
public sealed record DeliveryResult(DeliveryOutcome Outcome, string? ProviderMessageId, string? Error)
{
    /// <summary>A successful delivery.</summary>
    /// <param name="providerMessageId">The provider's message id.</param>
    /// <returns>The result.</returns>
    public static DeliveryResult Sent(string? providerMessageId = null) => new(DeliveryOutcome.Sent, providerMessageId, null);

    /// <summary>A temporary failure.</summary>
    /// <param name="error">The error.</param>
    /// <returns>The result.</returns>
    public static DeliveryResult Transient(string error) => new(DeliveryOutcome.Transient, null, error);

    /// <summary>A permanent failure.</summary>
    /// <param name="error">The error.</param>
    /// <returns>The result.</returns>
    public static DeliveryResult Permanent(string error) => new(DeliveryOutcome.Permanent, null, error);
}

/// <summary>The result of a channel test.</summary>
/// <param name="Success">Whether the test message was accepted.</param>
/// <param name="Detail">The server response or error.</param>
public sealed record ChannelTestResult(bool Success, string? Detail);
