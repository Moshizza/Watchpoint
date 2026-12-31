using Microsoft.Extensions.Logging;

namespace Watchpoint.Integration.Mqtt;

internal static partial class MqttLog
{
    [LoggerMessage(EventId = 5300, Level = LogLevel.Information, Message = "Connecting to MQTT broker at {Host}:{Port} (protocol {Protocol})")]
    public static partial void MqttConnecting(ILogger logger, string host, int port, string protocol);

    [LoggerMessage(EventId = 5301, Level = LogLevel.Information, Message = "Connected to MQTT broker at {Host}:{Port} (protocol {Protocol}, sessionPresent={SessionPresent})")]
    public static partial void MqttConnected(ILogger logger, string host, int port, string protocol, bool sessionPresent);

    [LoggerMessage(EventId = 5302, Level = LogLevel.Warning, Message = "Disconnected from MQTT broker: {Reason}")]
    public static partial void MqttDisconnected(ILogger logger, string reason);

    [LoggerMessage(EventId = 5303, Level = LogLevel.Debug, Message = "Subscribed to MQTT topics: {Topics}")]
    public static partial void MqttSubscribed(ILogger logger, string topics);

    [LoggerMessage(EventId = 5304, Level = LogLevel.Warning, Message = "Rate limit exceeded on topic {Topic}; property values are coalesced (logged once a minute)")]
    public static partial void MqttRateLimitExceeded(ILogger logger, string topic);

    [LoggerMessage(EventId = 5305, Level = LogLevel.Warning, Message = "Message rate far above the limit (topic {Topic}); events are still processed (logged once a minute)")]
    public static partial void MqttFlooding(ILogger logger, string topic);

    [LoggerMessage(EventId = 5306, Level = LogLevel.Warning, Message = "Failed to decode payload on topic {Topic}: {Error} (logged once a minute for each rule, counted in the diagnostics)")]
    public static partial void MqttPayloadDecodeFailed(ILogger logger, string topic, string error);

    [LoggerMessage(EventId = 5307, Level = LogLevel.Information, Message = "Discovered new MQTT device {NativeId} of type {DeviceType}")]
    public static partial void MqttDeviceDiscovered(ILogger logger, string nativeId, string deviceType);

    [LoggerMessage(EventId = 5308, Level = LogLevel.Warning, Message = "Device {NativeId} exceeded max devices limit; discarded (logged once a minute)")]
    public static partial void MqttMaxDevicesExceeded(ILogger logger, string nativeId);

    [LoggerMessage(EventId = 5309, Level = LogLevel.Warning, Message = "Stale timeout reached for device {NativeId}")]
    public static partial void MqttDeviceStale(ILogger logger, string nativeId);

    [LoggerMessage(EventId = 5311, Level = LogLevel.Warning, Message = "Too many messages of devices not imported yet: acknowledged {Topic} before it is stored; a crash or stop within the next seconds loses it")]
    public static partial void MqttAcknowledgedWhileHeld(ILogger logger, string topic);

    [LoggerMessage(EventId = 5312, Level = LogLevel.Warning, Message = "The broker keeps the session {Seconds} s only, not {Asked} s: messages of a longer interruption are lost")]
    public static partial void MqttSessionShortened(ILogger logger, uint seconds, uint asked);

    [LoggerMessage(EventId = 5313, Level = LogLevel.Warning, Message = "Messages arrive faster than they are processed: the oldest QoS 0 messages are dropped (logged once a minute, counted in the diagnostics)")]
    public static partial void MqttQueueFull(ILogger logger);

    [LoggerMessage(EventId = 5314, Level = LogLevel.Warning, Message = "Message on {Topic} over the limit of {Limit} bytes dropped (logged once a minute, counted in the diagnostics)")]
    public static partial void MqttMessageTooLarge(ILogger logger, string topic, int limit);

    [LoggerMessage(EventId = 5315, Level = LogLevel.Warning, Message = "A message could not be processed")]
    public static partial void MqttMessageFailed(ILogger logger, Exception exception);
}
