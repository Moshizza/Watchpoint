using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.ContractTests.Commands;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>C-MQTT's own spec test (§10) that needs the real integration runtime, commands and state (deferred from
/// T4.06 to T1.17b, since CMD verification wasn't implemented yet): commands to a simulated relay (a test publisher
/// replying state) with CMD verification.</summary>
[Trait("spec", "C-MQTT")]
public sealed class MqttEndToEndTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MQTT_I_004_Commands_to_a_simulated_relay_with_verification_end_to_end()
    {
        await using var broker = await MosquittoContainer.StartAsync(Ct);
        await using var node = await ContractNode.StartAsync(postgres, nameof(MQTT_I_004_Commands_to_a_simulated_relay_with_verification_end_to_end), Ct,
            new ContractNodeOptions
            {
                Stage = (builtinPath, key) => MqttPackage.Stage(Mqtt.ContentSource, AppContext.BaseDirectory, Path.Combine(builtinPath, "mqtt"), key),
            });
        using var admin = await node.AdminAsync(Ct);

        var connection = await Mqtt.ConnectAsync(node, broker);

        // The relay appears well after the connect: the first reconcile (it imports the broker) and its map rebuild are done.
        // Before that, the connect-time hold (IRT-U-067) would keep its first report anyway.
        await Eventually.UntilAsync(() => node.Get<IRegistryReader>().GetServersOfConnection(connection).Count > 0, TestTimeouts.Container,
            "the broker imported", ct: Ct);
        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Ct);
        await using var relay = await RelayMqttDevice.StartAsync(broker, "relay-1", Ct);
        var relayDevice = await Mqtt.WaitForDeviceAsync(node, connection, "relay-1");
        var states = node.Get<IStateReader>();

        // The connector's one delivery of relay-1's state comes before the import it causes (C-MQTT §6.1): the
        // sink holds it until the device map contains the device (IRT §7.4). Nothing publishes the state again.
        await Eventually.UntilAsync(() => On(states, relayDevice) == WpValue.Bool(false), TestTimeouts.Container,
            "the relay starts off in STA", ct: Ct);

        // End to end: API -> CMD -> IRT -> the connector publishes to relays/relay-1/set -> the simulated relay
        // "firmware" (RelayMqttDevice) applies it and republishes its state -> the connector reports the property
        // -> CMD's own expectedEffect (switchable.on = true) is confirmed from STA.
        var verified = await CommandSteps.UntilAsync(node, await CommandSteps.RequestAsync(admin, relayDevice, "switchable.switchOn"), CommandSteps.IsFinal,
            "the switchOn command finished");
        verified.State.ShouldBe(CommandState.Verified,
            verified.Failure is { } f ? $"{f.Category} {f.MessageKey} {string.Join(",", f.Args.Select(a => $"{a.Key}={a.Value}"))}" : node.Problems());
        relay.On.ShouldBeTrue("the simulated relay actually turned on");
        On(states, relayDevice).ShouldBe(WpValue.Bool(true));

        var off = await CommandSteps.UntilAsync(node, await CommandSteps.RequestAsync(admin, relayDevice, "switchable.switchOff"), CommandSteps.IsFinal,
            "the switchOff command finished");
        off.State.ShouldBe(CommandState.Verified, off.Failure is { } f2 ? $"{f2.Category} {f2.MessageKey}" : node.Problems());
        relay.On.ShouldBeFalse();
        On(states, relayDevice).ShouldBe(WpValue.Bool(false));
    }

    private static WpValue? On(IStateReader states, DeviceId relay) =>
        states.Get(relay.Value) is { IsSuccess: true } s && s.Value.Properties.TryGetValue(PropertyPath.FromTrusted("switchable.on"), out var p) ? p.Value : null;
}
