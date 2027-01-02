namespace Watchpoint.Integration.Mqtt;

/// <summary>The message keys of the diagnostics and of connection failures, resolved as <c>packages.watchpoint.integration.mqtt.&lt;key&gt;</c>.</summary>
internal static class MqttMessages
{
    public const string AuthenticationFailed = "messages.connection.authentication";
    public const string TlsFailed = "messages.connection.tls";
    public const string Unreachable = "messages.connection.unreachable";
    public const string ClientCertificateMissing = "messages.connection.clientCertificateMissing";
    public const string ConnectFailed = "messages.connection.refused";
    public const string SubscriptionRefused = "messages.connection.subscriptionRefused";
    public const string TestReceived = "messages.test.received";
    public const string TestNothing = "messages.test.nothing";
    public const string SniffResult = "messages.diagnostics.sniff";
    public const string SniffLost = "messages.diagnostics.sniffLost";
    public const string TestMappingResult = "messages.diagnostics.testMapping";
    public const string TestNoMatch = "messages.diagnostics.testNoMatch";
    public const string TestDecodeError = "messages.diagnostics.testDecodeError";
    public const string PublishResult = "messages.diagnostics.publish";
    public const string StatsResult = "messages.diagnostics.stats";
    public const string ItemConnected = "diagnostics.connected";
    public const string ItemReceived = "diagnostics.received";
    public const string ItemDecodeErrors = "diagnostics.decodeErrors";
    public const string ItemCoalesced = "diagnostics.coalesced";
    public const string ItemDropped = "diagnostics.dropped";
    public const string ItemQueueDropped = "diagnostics.queueDropped";
    public const string ItemOversized = "diagnostics.oversized";
    public const string ItemDevicesCreated = "diagnostics.devicesCreated";
    public const string ItemWaitingAcknowledgements = "diagnostics.waitingAcknowledgements";
    public const string ItemLastError = "diagnostics.lastError";

    /// <summary>Every key above, for the translation coverage test.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        AuthenticationFailed, TlsFailed, Unreachable, ClientCertificateMissing, ConnectFailed, SubscriptionRefused, TestReceived, TestNothing, SniffResult, SniffLost, TestMappingResult, TestNoMatch, TestDecodeError, PublishResult, StatsResult, ItemConnected, ItemReceived,
        ItemDecodeErrors, ItemCoalesced, ItemDropped, ItemQueueDropped, ItemOversized, ItemDevicesCreated, ItemWaitingAcknowledgements, ItemLastError,
    ];
}
