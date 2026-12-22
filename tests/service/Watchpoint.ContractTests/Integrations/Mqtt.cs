using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>MQTT connections for the contract tests.</summary>
internal static class Mqtt
{
    /// <summary>The connector's own project source (C-SIM §3 pattern generalised: see <see cref="Watchpoint.Integrations.Testing.ConnectorPackage"/>'s
    /// doc comment on why this must not be the shared test output).</summary>
    public static string ContentSource => Path.Combine(ContractNode.RepositoryRoot(), "src", "integrations", "Watchpoint.Integration.Mqtt");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Creates an MQTT connection against <paramref name="broker"/> with one dynamic device mapping (a
    /// <c>generic.binary-output</c> relay reporting <c>switchable.on</c> on <c>relays/{deviceId}/state</c>, retained)
    /// plus <c>switchable.switchOn</c>/<c>switchOff</c> command mappings publishing to <c>relays/{deviceId}/set</c>),
    /// waits until connected.</summary>
    public static async Task<ConnectionId> ConnectAsync(ContractNode node, MosquittoContainer broker)
    {
        var settings = $$"""
            {
              "host": "{{MosquittoContainer.Host}}",
              "port": {{broker.Port}},
              "allowPlain": true,
              "protocolVersion": "5.0",
              "cleanSession": true,
              "mappings": [
                {
                  "id": "relay-state",
                  "topic": "relays/{deviceId}/state",
                  "qos": 1,
                  "device": { "nativeId": "{deviceId}", "type": "generic.binary-output" },
                  "payload": { "format": "boolean" },
                  "property": "switchable.on"
                },
                {
                  "id": "relay-switch-on",
                  "topic": "cmd/switchable.switchOn",
                  "qos": 1,
                  "command": { "name": "switchable.switchOn", "publishTopic": "relays/{deviceId}/set", "payload": "{\"on\":true}", "qos": 1 }
                },
                {
                  "id": "relay-switch-off",
                  "topic": "cmd/switchable.switchOff",
                  "qos": 1,
                  "command": { "name": "switchable.switchOff", "publishTopic": "relays/{deviceId}/set", "payload": "{\"on\":false}", "qos": 1 }
                }
              ]
            }
            """;
        using var document = JsonDocument.Parse(settings);
        var manager = node.Get<IConnectionManager>();
        var created = await manager.CreateAsync(new NewConnection(LocalizedName.Of("MQTT " + Guid.NewGuid().ToString("N")[..6]),
            PackageId.FromTrusted(MqttPackage.Id), null, "mqtt.broker", document.RootElement.Clone(), new Dictionary<string, string>(),
            node.Get<IRegistryReader>().Root(), AutoImport: true, StartNow: true), Builders.Context, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? null : created.Error.Code.Value + " " + created.Error.DeveloperDetail + " "
            + string.Join(", ", created.Error.FieldErrors.Select(f => $"{f.Path}:{f.Code.Value}")));
        await Eventually.UntilAsync(() => node.Get<IConnectionManager>().GetStatus(created.Value).State == ConnectionState.Connected,
            TestTimeouts.Container, "the MQTT connection connected", ct: Ct);
        return created.Value;
    }

    /// <summary>Waits for <paramref name="nativeId"/> (created dynamically on its first message, C-MQTT §6.1) to be
    /// imported for <paramref name="connection"/>, and returns its device id. <c>Eventually.UntilAsync</c> only
    /// takes a synchronous probe, so this polls by hand to also re-run <c>DescribeAndReconcileAsync</c> each try.</summary>
    public static async Task<DeviceId> WaitForDeviceAsync(ContractNode node, ConnectionId connection, string nativeId)
    {
        var registry = node.Get<IRegistryReader>();
        var manager = node.Get<IConnectionManager>();
        var deadline = DateTimeOffset.UtcNow + TestTimeouts.Container;
        while (true)
        {
            (await manager.DescribeAndReconcileAsync(connection, Ct)).IsSuccess.ShouldBeTrue();
            var found = registry.GetServersOfConnection(connection)
                .Select(s => registry.FindDeviceByNativeId(s.Id, nativeId))
                .FirstOrDefault(d => d.IsSuccess);
            if (found is { IsSuccess: true })
            {
                return found.Value.Id;
            }

            (DateTimeOffset.UtcNow < deadline).ShouldBeTrue($"the relay device was imported: {node.Problems()}");
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
        }
    }
}

/// <summary>
/// A minimal real MQTT-connected relay (like a gateway device would be): publishes its own <c>on</c>/<c>off</c>
/// state (retained, so a reconnecting subscriber gets the current value) on <c>relays/{deviceId}/state</c>, and
/// replies to <c>relays/{deviceId}/set</c> (<c>{"on": true|false}</c>) by actually changing that state and
/// republishing it — the same round trip a real relay's firmware does.
/// </summary>
internal sealed class RelayMqttDevice : IAsyncDisposable
{
    private readonly IMqttClient _client;
    private readonly string _deviceId;
    private volatile bool _on;

    private RelayMqttDevice(IMqttClient client, string deviceId)
    {
        _client = client;
        _deviceId = deviceId;
    }

    /// <summary>The relay's own last known state (independent of what Watchpoint last observed).</summary>
    public bool On => _on;

    /// <summary>Republishes the current state (retained): the connector's first, retained delivery of this topic
    /// arrives as soon as it subscribes, which can be before the device is actually imported — dropped as an
    /// unknown device (C-MQTT §6.1) — so tests call this once import is confirmed, to get a value the sink accepts.</summary>
    public Task RepublishStateAsync(CancellationToken ct) => PublishStateAsync(ct);

    public static async Task<RelayMqttDevice> StartAsync(MosquittoContainer broker, string deviceId, CancellationToken ct)
    {
        var client = new MqttFactory().CreateMqttClient();
        var device = new RelayMqttDevice(client, deviceId);
        client.ApplicationMessageReceivedAsync += device.OnSetMessageAsync;

        await client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(MosquittoContainer.Host, broker.Port)
            .Build(), ct).ConfigureAwait(false);
        await client.SubscribeAsync($"relays/{deviceId}/set", MqttQualityOfServiceLevel.AtLeastOnce, ct).ConfigureAwait(false);
        await device.PublishStateAsync(ct).ConfigureAwait(false);
        return device;
    }

    private async Task OnSetMessageAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.ApplicationMessage.PayloadSegment.ToArray());
        _on = doc.RootElement.GetProperty("on").GetBoolean();
        await PublishStateAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private Task<MqttClientPublishResult> PublishStateAsync(CancellationToken ct) => _client.PublishAsync(new MqttApplicationMessageBuilder()
        .WithTopic($"relays/{_deviceId}/state")
        .WithPayload(_on ? "true" : "false")
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
        .WithRetainFlag(true)
        .Build(), ct);

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
