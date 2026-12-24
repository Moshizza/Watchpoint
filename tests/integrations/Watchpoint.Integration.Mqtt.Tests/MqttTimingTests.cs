using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using Shouldly;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Mqtt.Tests;

/// <summary>What the connector does when no message arrives (C-MQTT §5, §6.2).</summary>
public sealed class MqttTimingTests
{
    [Fact]
    public async Task MQTT_U_032_A_property_without_a_message_for_staleAfter_becomes_uncertain()
    {
        var (connector, context) = await ConnectorAsync(new
        {
            staleAfter = "PT10M",
            mappings = new object[]
            {
                Rule("temp", staleAfter: null),
                Rule("fast", staleAfter: "PT1M"),
            },
        });
        await SendAsync(connector, "temp/d1", "1");
        await SendAsync(connector, "fast/d2", "2");
        context.Sink.Properties.Count.ShouldBe(2);

        context.FakeTime.Advance(TimeSpan.FromSeconds(61));
        connector.CheckStaleDevices();
        connector.CheckStaleDevices();

        var stale = context.Sink.Properties.Skip(2).ShouldHaveSingleItem();
        stale.Device.NativeId.ShouldBe("d2");
        stale.Value.ShouldBe(context.Sink.Properties[1].Value);
        stale.Quality.ShouldBe(Quality.Uncertain);

        context.FakeTime.Advance(TimeSpan.FromMinutes(10));
        connector.CheckStaleDevices();
        context.Sink.Properties.Skip(3).ShouldHaveSingleItem().Device.NativeId.ShouldBe("d1");

        await SendAsync(connector, "fast/d2", "3");
        context.Sink.Properties[^1].Quality.ShouldBe(Quality.Good);
    }

    [Fact]
    public async Task MQTT_U_033_A_value_kept_back_by_the_rate_limit_is_reported_when_the_window_ends()
    {
        var (connector, context) = await ConnectorAsync(new { maxMessagesPerSecond = 1, mappings = new object[] { Rule("temp", null) } });
        await SendAsync(connector, "temp/d1", "1");
        await SendAsync(connector, "temp/d1", "2");
        await SendAsync(connector, "temp/d1", "3");
        context.Sink.Properties.Count.ShouldBe(1);

        context.FakeTime.Advance(TimeSpan.FromSeconds(1));

        context.Sink.Properties.Count.ShouldBe(2);
        context.Sink.Properties[^1].Value.ToString().ShouldContain("3");

        context.FakeTime.Advance(TimeSpan.FromSeconds(5));
        context.Sink.Properties.Count.ShouldBe(2);
    }

    private static object Rule(string topic, string? staleAfter) => new
    {
        id = "r_" + topic,
        topic = topic + "/{id}",
        property = "measurement.value",
        payload = new { format = "number" },
        staleAfter,
    };

    private static async Task<(MqttConnector Connector, TestConnectorContext Context)> ConnectorAsync(object more)
    {
        var settings = JsonSerializer.SerializeToNode(more)!.AsObject();
        settings["host"] = "localhost";
        settings["allowPlain"] = true;
        settings["tls"] = JsonSerializer.SerializeToNode(new { enabled = false });
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(settings), TestTime.CreateProvider());
        var connector = new MqttConnector();
        (await connector.InitializeAsync(context, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        return (connector, context);
    }

    private static Task SendAsync(MqttConnector connector, string topic, string payload) =>
        connector.ProcessApplicationMessageAsync(new MqttApplicationMessageReceivedEventArgs("c1",
            new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).Build(),
            new MQTTnet.Packets.MqttPublishPacket(), (_, _) => Task.CompletedTask));
}
