using MQTTnet;
using MQTTnet.Client;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Sdk.Logging;

namespace Watchpoint.Integration.Mqtt;

/// <summary>
/// The protocol trace of the broker link (INT §10): packets both ways, with topic, size and the beginning of the payload. No user
/// name, password or key is written; what a peer echoes of them is masked. Nothing is formatted while the trace is off.
/// </summary>
internal sealed class MqttTrace(ILogger logger, Func<SecretMask> mask)
{
    public async Task<MqttClientConnectResult> ConnectAsync(IMqttClient client, MqttClientOptions options, MqttSettings settings, CancellationToken ct)
    {
        Write("SENT", () => $"CONNECT {settings.Host}:{settings.Port} client {options.ClientId}, MQTT {settings.ProtocolVersion}, clean session {options.CleanSession}");
        var result = await client.ConnectAsync(options, ct).ConfigureAwait(false);
        Write("RECEIVED", () => $"CONNACK {result.ResultCode}, session present {result.IsSessionPresent}");
        return result;
    }

    public async Task<MqttClientSubscribeResult> SubscribeAsync(IMqttClient client, MqttClientSubscribeOptions options, CancellationToken ct)
    {
        Write("SENT", () => "SUBSCRIBE " + string.Join(", ", options.TopicFilters.Select(f => $"{f.Topic} (QoS {(int)f.QualityOfServiceLevel})")));
        var result = await client.SubscribeAsync(options, ct).ConfigureAwait(false);
        Write("RECEIVED", () => "SUBACK " + string.Join(", ", result.Items.Select(i => i.ResultCode.ToString())));
        return result;
    }

    public async Task<MqttClientPublishResult> PublishAsync(IMqttClient client, MqttApplicationMessage message, CancellationToken ct)
    {
        Message("SENT", message);
        var result = await client.PublishAsync(message, ct).ConfigureAwait(false);
        Write("RECEIVED", () => $"PUBLISH result {result.ReasonCode} for {message.Topic}");
        return result;
    }

    public async Task DisconnectAsync(IMqttClient client, CancellationToken ct)
    {
        Write("SENT", static () => "DISCONNECT");
        await client.DisconnectAsync(new MqttClientDisconnectOptions(), ct).ConfigureAwait(false);
    }

    /// <summary>A PUBLISH packet, either way.</summary>
    public void Message(string direction, MqttApplicationMessage message)
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            var known = mask();
            var payload = RedactionExtensions.Excerpt(message.PayloadSegment, known.Apply, known.MaxBytes);
            Write(direction, () => $"PUBLISH {message.Topic} (QoS {(int)message.QualityOfServiceLevel}, retain {message.Retain}), {payload}");
        }
    }

    private void Write(string direction, Func<string> line)
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogProtocolTrace(true, direction, mask().Apply(line()));
        }
    }
}
