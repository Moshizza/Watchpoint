using System.Net;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Sdk.Resilience;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.Integration.Mqtt.Tests;

/// <summary>A message of the broker is reported once (spec C-MQTT §6.2, #900).</summary>
public sealed class MqttDeliveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MQTT_U_039_After_reconnects_a_message_is_still_reported_once()
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        var (connector, context) = await ConnectorAsync(port);
        using (context)
        await using (connector)
        {
            // Refused twice and dropped once: each attempt opens a link anew.
            await connector.StartAsync(Ct);
            await ReportedAsync(context, ConnectionStatus.Disconnected, 1);
            await RetryUntilAsync(context, ConnectionStatus.Disconnected, 2);
            await server.StartAsync();
            await RetryUntilAsync(context, ConnectionStatus.Connected, 1);
            await server.DisconnectClientAsync(ClientId(context));
            await RetryUntilAsync(context, ConnectionStatus.Connected, 2);

            await PublishAsync(server, "sensors/s1/events", MqttQualityOfServiceLevel.AtLeastOnce);
            await PublishAsync(server, "sensors/s2/events", MqttQualityOfServiceLevel.AtLeastOnce);
            await Eventually.UntilAsync(() => context.Sink.Events.Any(e => e.Device.NativeId == "s2"), because: "both came", ct: Ct);
            await connector.StopAsync(Ct);
        }

        context.Sink.Events.Select(e => e.Device.NativeId).ShouldBe(["s1", "s2"]);
        await server.StopAsync();
    }

    [Fact]
    public async Task MQTT_U_040_A_broker_that_answers_nothing_any_more_does_not_hold_up_a_stop()
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        var silent = false;
        var never = new TaskCompletionSource();
        server.InterceptingInboundPacketAsync += _ => Volatile.Read(ref silent) ? never.Task : Task.CompletedTask;
        await server.StartAsync();
        var (connector, context) = await ConnectorAsync(port);
        using (context)
        await using (connector)
        {
            await connector.StartAsync(Ct);
            await ReportedAsync(context, ConnectionStatus.Connected, 1);
            Volatile.Write(ref silent, true);

            var clock = TimeProvider.System;
            var started = clock.GetTimestamp();
            await connector.StopAsync(Ct);
            clock.GetElapsedTime(started).ShouldBeLessThan(UnfinishedReports.Patience + TimeSpan.FromSeconds(4), "the rest of the stop has its own time");
        }

        never.SetResult();
        await server.StopAsync();
    }

    [Fact]
    public async Task MQTT_U_041_A_message_that_comes_during_a_stop_is_left_to_the_next_instance()
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        await server.StartAsync();
        var (connector, context) = await ConnectorAsync(port);
        using (context)
        {
            // The stop waits for the first message, and the second one comes meanwhile.
            context.Sink.FlushDelay = TimeSpan.FromMilliseconds(300);
            await using (connector)
            {
                await connector.StartAsync(Ct);
                await ReportedAsync(context, ConnectionStatus.Connected, 1);
                await PublishAsync(server, "sensors/s1/events", MqttQualityOfServiceLevel.AtLeastOnce);
                await Eventually.UntilAsync(() => context.Sink.Events.Count == 1, because: "the first came", ct: Ct);
                var stopping = connector.StopAsync(Ct).AsTask();
                await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
                stopping.IsCompleted.ShouldBeFalse("the stop waits for the first");
                await PublishAsync(server, "sensors/s2/events", MqttQualityOfServiceLevel.AtLeastOnce);
                await stopping;
            }

            context.Sink.Events.Count.ShouldBe(1);
            await using var next = new MqttConnector();
            (await next.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue();
            await next.StartAsync(Ct);
            await Eventually.UntilAsync(() => context.Sink.Events.Count == 2, because: "the second came", ct: Ct);
            await next.StopAsync(Ct);
            context.Sink.Events.Select(e => e.Device.NativeId).ShouldBe(["s1", "s2"]);
        }

        await server.StopAsync();
    }

    [Fact]
    public async Task MQTT_U_042_A_stop_while_the_subscription_is_not_answered_yet_ends_quietly()
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.InterceptingOutboundPacketAsync += e =>
        {
            if (e.Packet is not MqttSubAckPacket)
            {
                return Task.CompletedTask;
            }

            asked.TrySetResult();
            return answer.Task;
        };
        await server.StartAsync();
        var (connector, context) = await ConnectorAsync(port);
        using (context)
        await using (connector)
        {
            await connector.StartAsync(Ct);
            await asked.Task.WaitAsync(Ct);

            // Nobody waits for the answer any more when it comes, and the stop asks the broker something else.
            var stopping = connector.StopAsync(Ct).AsTask();
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
            answer.SetResult();
            await stopping;
        }

        await server.StopAsync();
    }

    private static MqttServer Server(int port) => new MqttFactory().CreateMqttServer(new MqttServerOptionsBuilder()
        .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
        .WithDefaultEndpointBoundIPV6Address(IPAddress.None).WithDefaultEndpointPort(port).WithPersistentSessions().Build());

    private static string ClientId(TestConnectorContext context) => $"watchpoint-{context.Connection.Id:N}";

    private static Task PublishAsync(MqttServer server, string topic, MqttQualityOfServiceLevel qos) =>
        server.InjectApplicationMessage(new InjectedMqttApplicationMessage(new MqttApplicationMessageBuilder()
            .WithTopic(topic).WithPayload("{}").WithQualityOfServiceLevel(qos).Build())
        { SenderClientId = string.Empty }, Ct);

    private static Task ReportedAsync(TestConnectorContext context, ConnectionStatus status, int times) =>
        Eventually.UntilAsync(() => context.Health.History.Count(h => h.Status == status) >= times, because: $"{status} {times}", ct: Ct);

    /// <summary>The time of the connector goes on until it has tried again.</summary>
    private static Task RetryUntilAsync(TestConnectorContext context, ConnectionStatus status, int times) =>
        Eventually.UntilAsync(() =>
        {
            context.FakeTime.Advance(TimeSpan.FromSeconds(1));
            return context.Health.History.Count(h => h.Status == status) >= times;
        }, because: $"{status} {times}", ct: Ct);

    private static async Task<(MqttConnector Connector, TestConnectorContext Context)> ConnectorAsync(int port, string keepAlive = "PT30S", TimeSpan? answerTime = null)
    {
        var settings = JsonSerializer.SerializeToElement(new
        {
            host = "127.0.0.1",
            port,
            allowPlain = true,
            keepAlive,
            tls = new { enabled = false },
            mappings = new object[]
            {
                new { id = "r1", topic = "sensors/{id}/events", qos = 1, device = new { nativeId = "{id}" }, payload = new { format = "json" }, @event = "thresholdCrossed" },
            },
        });
        var context = new TestConnectorContext(settings, TestTime.CreateProvider());
        var connector = answerTime is { } limit ? new MqttConnector { AnswerTime = limit } : new MqttConnector();
        (await connector.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue();
        return (connector, context);
    }

    [Theory]
    [InlineData("PT30S")]
    [InlineData("PT0S")]   // no keep-alive: the connector asks itself
    public async Task MQTT_U_043_A_quiet_broker_leaves_no_silence(string keepAlive)
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        await server.StartAsync();
        var (connector, context) = await ConnectorAsync(port, keepAlive);
        using (context)
        await using (connector)
        {
            await connector.StartAsync(Ct);
            await ReportedAsync(context, ConnectionStatus.Connected, 1);
            await QuietAsync(context, () => Connected(context) >= 5);
            context.Health.History.Count(h => h.Status == ConnectionStatus.Connecting).ShouldBe(1, "always the same link");
        }

        await server.StopAsync();
    }

    [Fact]
    public async Task MQTT_U_044_A_broker_that_answers_nothing_any_more_is_disconnected_after_three_questions()
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        var pings = 0;
        var never = new TaskCompletionSource();
        server.InterceptingInboundPacketAsync += e =>
        {
            if (e.Packet is not MQTTnet.Packets.MqttPingReqPacket)
            {
                return Task.CompletedTask;
            }

            Interlocked.Increment(ref pings);
            return never.Task;
        };
        await server.StartAsync();
        var (connector, context) = await ConnectorAsync(port, "PT0S", TimeSpan.FromMilliseconds(200));
        using (context)
        await using (connector)
        {
            try
            {
                await connector.StartAsync(Ct);
                await ReportedAsync(context, ConnectionStatus.Connected, 1);
                await QuietAsync(context, () => context.Health.History.Any(h => h.Status == ConnectionStatus.Disconnected));
                context.Health.History.Single(h => h.Status == ConnectionStatus.Disconnected).Reason!.Key.ShouldBe("connection.timeout");
                Connected(context).ShouldBe(1, "a question without an answer is no sign of life");

                // Like a lost link: connected anew.
                await RetryUntilAsync(context, ConnectionStatus.Connected, 2);
            }
            finally
            {
                never.SetResult();
            }
        }

        await server.StopAsync();
    }

    [Fact]
    public async Task MQTT_U_046_A_broker_that_answers_or_sends_now_and_then_keeps_its_link()
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        var pings = 0;
        server.InterceptingInboundPacketAsync += async e =>
        {
            if (e.Packet is not MQTTnet.Packets.MqttPingReqPacket)
            {
                return;
            }

            // First every third question is answered, then none, but a message comes each time.
            var ping = Interlocked.Increment(ref pings);
            e.ProcessPacket = ping <= 6 && ping % 3 == 0;
            if (ping > 6)
            {
                await PublishAsync(server, "sensors/s1/events", MqttQualityOfServiceLevel.AtMostOnce);
            }
        };
        await server.StartAsync();
        var (connector, context) = await ConnectorAsync(port, "PT0S", TimeSpan.FromMilliseconds(200));
        using (context)
        await using (connector)
        {
            await connector.StartAsync(Ct);
            await ReportedAsync(context, ConnectionStatus.Connected, 1);
            await QuietAsync(context, () => Volatile.Read(ref pings) >= 12);
            context.Health.History.ShouldNotContain(h => h.Status == ConnectionStatus.Disconnected);
        }

        await server.StopAsync();
    }

    [Fact]
    public async Task MQTT_U_048_What_the_broker_says_of_its_gateway_is_not_overwritten_by_the_connection()
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        var (connector, context) = await ConnectorAsync(port);
        var before = new System.Collections.Concurrent.ConcurrentQueue<Connectivity?>();
        server.InterceptingSubscriptionAsync += e =>
        {
            // The retained message comes right after this: what the connection itself says has to be said by now.
            before.Enqueue(Broker(context).LastOrDefault()?.Connectivity);
            return Task.CompletedTask;
        };
        await server.StartAsync();
        using (context)
        await using (connector)
        {
            await connector.StartAsync(Ct);
            await ReportedAsync(context, ConnectionStatus.Connected, 1);
            before.ShouldNotBeEmpty();
            before.ShouldAllBe(c => c == Connectivity.Online);

            await server.StopAsync();
            await RetryUntilAsync(context, ConnectionStatus.Disconnected, 1);
            var lost = Broker(context)[^1];
            (lost.Connectivity, lost.Reason).ShouldBe((Connectivity.Unknown, "connectionLost"));
        }
    }

    [Fact]
    public async Task MQTT_U_049_A_link_lost_while_subscribing_leaves_the_broker_unknown()
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        server.InterceptingSubscriptionAsync += e =>
        {
            e.CloseConnection = true;
            return Task.CompletedTask;
        };
        await server.StartAsync();
        var (connector, context) = await ConnectorAsync(port);
        using (context)
        await using (connector)
        {
            await connector.StartAsync(Ct);
            await ReportedAsync(context, ConnectionStatus.Disconnected, 1);
            Broker(context).Select(h => h.Connectivity).ShouldBe([Connectivity.Online, Connectivity.Unknown]);
        }

        await server.StopAsync();
    }

    private static List<RecordedServerHealth> Broker(TestConnectorContext context) => [.. context.Sink.ServerHealths.Where(h => h.ServerNativeId == "broker")];

    [Fact]
    public async Task MQTT_U_045_A_connector_that_hangs_in_a_message_is_silent()
    {
        var port = TestPorts.Free();
        using var server = Server(port);
        await server.StartAsync();
        var (connector, context) = await ConnectorAsync(port);
        using (context)
        await using (connector)
        {
            await connector.StartAsync(Ct);
            await ReportedAsync(context, ConnectionStatus.Connected, 1);
            context.Sink.FlushDelay = TimeSpan.FromDays(1);
            try
            {
                await PublishAsync(server, "sensors/s1/events", MqttQualityOfServiceLevel.AtMostOnce);
                await Eventually.UntilAsync(() => context.Sink.Events.Count == 1, because: "it is processed", ct: Ct);

                // The first look cannot know yet that it hangs.
                await QuietAsync(context, minutes: 3);
                var before = Connected(context);
                before.ShouldBeLessThanOrEqualTo(2);
                await QuietAsync(context, minutes: 40);
                Connected(context).ShouldBe(before);
            }
            finally
            {
                // A stop without a limit would wait for the message.
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await connector.StopAsync(stop.Token);
            }
        }

        await server.StopAsync();
    }

    private static int Connected(TestConnectorContext context) => context.Health.History.Count(h => h.Status == ConnectionStatus.Connected);

    private static Task QuietAsync(TestConnectorContext context, Func<bool> condition) =>
        Eventually.UntilAsync(() =>
        {
            context.FakeTime.Advance(TimeSpan.FromSeconds(30));
            return condition();
        }, because: "quiet", ct: Ct);

    private static async Task QuietAsync(TestConnectorContext context, int minutes)
    {
        for (var i = 0; i < minutes * 2; i++)
        {
            context.FakeTime.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, Ct);
        }
    }
}
