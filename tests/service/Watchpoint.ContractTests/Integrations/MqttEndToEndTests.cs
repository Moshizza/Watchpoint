using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.ContractTests.Commands;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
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
        await using var relay = await RelayMqttDevice.StartAsync(broker, "relay-1", Ct);

        await using var node = await ContractNode.StartAsync(postgres, nameof(MQTT_I_004_Commands_to_a_simulated_relay_with_verification_end_to_end), Ct,
            new ContractNodeOptions
            {
                Stage = (builtinPath, key) => MqttPackage.Stage(Mqtt.ContentSource, AppContext.BaseDirectory, Path.Combine(builtinPath, "mqtt"), key),
            });
        using var admin = await node.AdminAsync(Ct);

        var connection = await Mqtt.ConnectAsync(node, broker);
        var relayDevice = await Mqtt.WaitForDeviceAsync(node, connection, "relay-1");
        var states = node.Get<IStateReader>();

        // The connector's first (retained) delivery of relay-1's state can race the device's own import — dropped as
        // an unknown device (C-MQTT §6.1) if it wins — so keep republishing until the connector's own device map
        // (rebuilt off the registry asynchronously after each import, independently of this test's own registry
        // reads) has caught up and the property actually reaches STA.
        var deadline = DateTimeOffset.UtcNow + TestTimeouts.Container;
        while (On(states, relayDevice) != WpValue.Bool(false))
        {
            await relay.RepublishStateAsync(Ct);
            (DateTimeOffset.UtcNow < deadline).ShouldBeTrue($"the relay starts off in STA: {node.Problems()}");
            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Ct);
        }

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
