using Watchpoint.Integration.Sdk.Logging;
using Watchpoint.Integration.Testing.Logging;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.Integration.Mqtt.Tests;

/// <summary>The connection diagnostics of the connector (spec C-MQTT §8, test MQTT-U-020).</summary>
public sealed class MqttDiagnosticsTests
{
    private const string Password = "s3cret-Pa55word";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MQTT_U_020_Sniff_samples_topics_and_payloads_until_the_message_limit()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port);

        var running = RunAsync(connector, "sniff", new { filter = "site/#", duration = "PT10S", max = 3 });
        await broker.SubscribedAsync("site/#");
        await broker.PublishAsync("site/a/temp", """{"v":1}""");
        await broker.PublishAsync("other/b", "not asked for");
        await broker.PublishAsync("site/b/temp", "two\nlines");
        await broker.PublishAsync("site/c/temp", "3");
        await broker.PublishAsync("site/d/temp", "beyond the limit");

        // The clock does not move: the message limit alone ends the capture.
        var message = Succeeded(await running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        message.Key.ShouldBe("messages.diagnostics.sniff");
        message.Args["count"].ShouldBe(3);
        var samples = (string)message.Args["samples"]!;
        samples.Split('\n').Length.ShouldBe(3, "one line per message");
        samples.ShouldContain("site/a/temp");
        samples.ShouldContain("""{"v":1}""");
        samples.ShouldContain("two\\nlines");
        samples.ShouldNotContain("other/b");
        samples.ShouldNotContain("beyond the limit");
        await broker.DisconnectedAsync();
    }

    [Fact]
    public async Task MQTT_U_020_Sniff_ends_after_its_duration_with_nothing_received()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, context) = await ConnectorAsync(broker.Port);

        var running = RunAsync(connector, "sniff", new { filter = "quiet/#", duration = "PT10S" });
        await broker.SubscribedAsync("quiet/#");
        context.FakeTime.Advance(TimeSpan.FromSeconds(9));
        running.IsCompleted.ShouldBeFalse("the duration has not passed");
        context.FakeTime.Advance(TimeSpan.FromSeconds(1));

        var message = Succeeded(await running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        message.Args["count"].ShouldBe(0);
        await broker.DisconnectedAsync();
    }

    [Fact]
    public async Task MQTT_U_020_Sniff_truncates_payloads_at_one_kilobyte_and_bounds_the_whole_result()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port);

        var running = RunAsync(connector, "sniff", new { filter = "big/#", max = 1 });
        await broker.SubscribedAsync("big/#");
        await broker.PublishAsync("big/one", new string('x', 1024) + new string('Q', 5000));
        var samples = (string)Succeeded(await running.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Args["samples"]!;
        samples.ShouldContain(new string('x', 1024));
        samples.ShouldNotContain("Q");
        samples.ShouldContain("6024");

        var many = RunAsync(connector, "sniff", new { filter = "many/#", max = 1000 });
        await broker.SubscribedAsync("many/#");
        for (var i = 0; i < 1000; i++)
        {
            await broker.PublishAsync("many/" + i, new string('z', 1024));
        }

        var message = Succeeded(await many.WaitAsync(TimeSpan.FromSeconds(60), Ct));
        ((string)message.Args["samples"]!).Length.ShouldBeLessThanOrEqualTo(256 * 1024);
        message.Args["count"].ShouldBe(1000);
        ((int)message.Args["omitted"]!).ShouldBeGreaterThan(0);
    }

    [Theory]
    [InlineData("""{"filter":""}""", "/filter")]
    [InlineData("""{"filter":"a/#/b"}""", "/filter")]
    [InlineData("""{"filter":"a/b+"}""", "/filter")]
    [InlineData("""{"filter":"$share/group/a"}""", "/filter")]
    [InlineData("""{"max":0}""", "/max")]
    [InlineData("""{"max":1001}""", "/max")]
    [InlineData("""{"duration":"PT0S"}""", "/duration")]
    [InlineData("""{"duration":"PT61S"}""", "/duration")]
    [InlineData("""{"duration":"ten seconds"}""", "/duration")]
    public async Task MQTT_U_020_Sniff_refuses_arguments_out_of_bounds_before_connecting(string args, string path)
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port);

        var result = await ((IDiagnostics)connector).RunActionAsync("sniff", Json(args), Ct);

        result.IsSuccess.ShouldBeFalse();
        result.Error.FieldErrors.Single().Path.ShouldBe(path);
        broker.Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task MQTT_U_020_Sniff_leaves_the_connections_own_session_and_messages_alone()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, context) = await ConnectorAsync(broker.Port);
        await connector.StartAsync(Ct);
        await broker.SubscribedAsync("sensors/+/temp");

        var running = RunAsync(connector, "sniff", new { filter = "#", max = 2 });
        await broker.SubscribedAsync("#");
        await broker.PublishAsync("sensors/s1/temp", "1", MqttQualityOfServiceLevel.AtLeastOnce);
        await broker.PublishAsync("sensors/s2/temp", "2", MqttQualityOfServiceLevel.AtLeastOnce);
        Succeeded(await running.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Args["count"].ShouldBe(2);
        await broker.PublishAsync("sensors/s3/temp", "3", MqttQualityOfServiceLevel.AtLeastOnce);

        await Eventually.UntilAsync(() => context.Sink.Properties.Count == 3, because: "the pipeline gets every message", ct: Ct);
        broker.Connections.Count.ShouldBe(2);
        broker.Connections.Distinct().Count().ShouldBe(2, "the sniffer has a client id of its own: it takes over no session");
        broker.Disconnections.ShouldBe([broker.Connections[1]], "only the sniffer left");
        broker.CleanSessions[1].ShouldBeTrue("the broker keeps nothing for the sniffer");
        await connector.StopAsync(Ct);
    }

    [Fact]
    public async Task MQTT_U_020_Publish_sends_the_message_as_asked_over_the_connection()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port);
        await connector.StartAsync(Ct);
        await broker.SubscribedAsync("sensors/+/temp");

        var message = Succeeded(await RunAsync(connector, "publish", new { topic = "relays/r1/set", payload = """{"on":true}""", qos = 2, retain = true }));

        message.Key.ShouldBe("messages.diagnostics.publish");
        message.Args["topic"].ShouldBe("relays/r1/set");
        await Eventually.UntilAsync(() => broker.Published.Count == 1, because: "the broker received it", ct: Ct);
        var sent = broker.Published.Single();
        (sent.Topic, Encoding.UTF8.GetString(sent.PayloadSegment), sent.QualityOfServiceLevel, sent.Retain)
            .ShouldBe(("relays/r1/set", """{"on":true}""", MqttQualityOfServiceLevel.ExactlyOnce, true));
        broker.Connections.Count.ShouldBe(1, "no second client");
        await connector.StopAsync(Ct);
    }

    [Theory]
    [InlineData("""{"payload":"x"}""", "/topic")]
    [InlineData("""{"topic":"a/+/b"}""", "/topic")]
    [InlineData("""{"topic":"a/#"}""", "/topic")]
    [InlineData("""{"topic":"a","qos":3}""", "/qos")]
    public async Task MQTT_U_020_Publish_refuses_a_bad_topic_or_qos(string args, string path)
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port);

        var result = await ((IDiagnostics)connector).RunActionAsync("publish", Json(args), Ct);

        result.IsSuccess.ShouldBeFalse();
        result.Error.FieldErrors.Single().Path.ShouldBe(path);
    }

    [Fact]
    public async Task MQTT_U_020_Publish_without_a_link_fails()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port);

        var result = await RunAsync(connector, "publish", new { topic = "a/b" });

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe("mqtt.diagnostics.not_connected");
    }

    [Fact]
    public async Task MQTT_U_020_TestMapping_decodes_a_payload_and_publishes_and_reports_nothing()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, context) = await ConnectorAsync(broker.Port);
        const string rule = """
            {"id":"t","topic":"site/{building}/{deviceId}/temp","property":"measurement.value",
             "device":{"nativeId":"{building}-{deviceId}","type":"generic.analog-input","name":"{deviceId} temperature"},
             "payload":{"format":"json","path":"$.value","timestampPath":"$.ts","timestampFormat":"unixS","scale":2}}
            """;

        var message = Succeeded(await RunAsync(connector, "testMapping", new { rule, topic = "site/hq/s1/temp", payload = """{"value":21,"ts":1700000000}""" }));

        message.Key.ShouldBe("messages.diagnostics.testMapping");
        (message.Args["deviceId"], message.Args["type"], message.Args["name"]).ShouldBe(("hq-s1", "generic.analog-input", "s1 temperature"));
        (message.Args["target"], message.Args["value"]).ShouldBe(("measurement.value", "42"));
        message.Args["time"].ShouldBe(new DateTimeOffset(2023, 11, 14, 22, 13, 20, TimeSpan.Zero));

        Succeeded(await RunAsync(connector, "testMapping", new { rule, topic = "elsewhere", payload = "{}" })).Key.ShouldBe("messages.diagnostics.testNoMatch");
        var failed = Succeeded(await RunAsync(connector, "testMapping", new { rule, topic = "site/hq/s1/temp", payload = "not json" }));
        failed.Key.ShouldBe("messages.diagnostics.testDecodeError");

        var events = Succeeded(await RunAsync(connector, "testMapping",
            new { rule = """{"id":"e","topic":"doors/{deviceId}","event":"door.forced"}""", topic = "doors/d1", payload = """{"by":"x"}""" }));
        (events.Args["target"], events.Args["value"]).ShouldBe(("door.forced", "by=x"));

        context.Sink.Properties.ShouldBeEmpty();
        context.Sink.Events.ShouldBeEmpty();
        context.Sink.InventoryChanges.ShouldBeEmpty();
        broker.Connections.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"id":1,"topic":"a","property":"p"}""")]
    [InlineData("""{"id":"x","topic":"a"}""")]
    [InlineData("""{"id":"x","topic":"a","property":"p","payload":{"scale":"two"}}""")]
    [InlineData("""{"id":"x","topic":"a","command":{}}""")]
    [InlineData("""{"id":"x","topic":"a","command":{"name":"c","publishTopic":"b"}}""")]
    public async Task MQTT_U_020_TestMapping_refuses_a_rule_it_cannot_use(string rule)
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port);

        var result = await RunAsync(connector, "testMapping", new { rule, topic = "a", payload = "1" });

        result.IsSuccess.ShouldBeFalse();
        result.Error.FieldErrors.ShouldAllBe(f => f.Path.StartsWith("/rule"));
    }

    [Fact]
    public async Task MQTT_U_020_Stats_count_messages_per_rule_errors_drops_and_devices()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port, maxMessagesPerSecond: 2);
        await InjectAsync(connector, "sensors/s1/temp", "1");
        await InjectAsync(connector, "sensors/s1/temp", "not a number");
        for (var i = 0; i < 5; i++)
        {
            // Over 2 a second per topic the latest value of the rest is kept (coalesced); what has none is dropped.
            await InjectAsync(connector, "sensors/s1/temp", "2");
        }

        await InjectAsync(connector, "sensors/s1/temp", "no value at all");

        var message = Succeeded(await RunAsync(connector, "stats", new { }));

        message.Key.ShouldBe("messages.diagnostics.stats");
        message.Args["rules"].ShouldBe("r1: 8 messages, 1 decode errors");
        (message.Args["received"], message.Args["decodeErrors"], message.Args["devicesCreated"]).ShouldBe((8L, 1L, 1L));
        (message.Args["coalesced"], message.Args["dropped"]).ShouldBe((5L, 1L));
        ((string)message.Args["lastError"]!).ShouldStartWith("r1: ");

        var items = await ((IDiagnostics)connector).GetDiagnosticsAsync(Ct);
        items.Select(i => i.Id).ShouldBe(["connected", "received", "decodeErrors", "coalesced", "dropped", "queueDropped", "oversized", "devicesCreated", "waitingAcknowledgements", "lastError"]);
    }

    [Fact]
    public async Task MQTT_U_020_No_result_contains_a_secret()
    {
        await using var broker = await Broker.StartAsync("u", Password);
        var (connector, _) = await ConnectorAsync(broker.Port, username: "u", password: Password);
        await connector.StartAsync(Ct);
        await broker.SubscribedAsync("sensors/+/temp");
        var results = new List<Result<ConnectorMessage>>();

        var running = RunAsync(connector, "sniff", new { filter = "#", max = 3 });
        await broker.SubscribedAsync("#");
        await broker.PublishAsync("leak/" + Password, "topic carries it");
        await broker.PublishAsync("leak/payload", "password=" + Password);
        await broker.PublishAsync("leak/edge", new string('x', 1020) + Password);
        results.Add(await running.WaitAsync(TimeSpan.FromSeconds(30), Ct));

        results.Add(await RunAsync(connector, "testMapping",
            new { rule = """{"id":"x","topic":"a","property":"p","payload":{"format":"number"}}""", topic = "a", payload = Password }));
        results.Add(await RunAsync(connector, "publish", new { topic = "out/" + Password, payload = Password }));
        await InjectAsync(connector, "sensors/s1/temp", Password);
        results.Add(await RunAsync(connector, "stats", new { }));

        var texts = results.Select(Succeeded).SelectMany(m => m.Args.Values).Select(v => v?.ToString() ?? string.Empty)
            .Concat((await ((IDiagnostics)connector).GetDiagnosticsAsync(Ct)).Select(i => i.Value.ToString()!))
            .ToList();
        texts.ShouldAllBe(t => !t.Contains(Password) && !t.Contains("s3cr"));
        await connector.StopAsync(Ct);
    }

    [Fact]
    public async Task MQTT_U_020_A_refused_sniff_says_why_without_the_credentials()
    {
        await using var broker = await Broker.StartAsync("u", "another");
        var (connector, _) = await ConnectorAsync(broker.Port, username: "u", password: Password);

        var result = await RunAsync(connector, "sniff", new { });

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe("mqtt.diagnostics.sniff_failed");
        (result.Error.DeveloperDetail + string.Join(' ', result.Error.Args.Values)).ShouldNotContain(Password);
    }

    [Fact]
    public async Task MQTT_U_020_The_manifest_declares_the_actions_and_publish_writes_to_a_device()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "global.json")))
        {
            root = root.Parent!;
        }

        var path = Path.Combine(root.FullName, "src", "integrations", "Watchpoint.Integration.Mqtt", "manifest.json");
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct));

        var actions = manifest.RootElement.GetProperty("connectors")[0].GetProperty("diagnosticActions").EnumerateArray()
            .Select(a => (a.GetProperty("id").GetString(), a.TryGetProperty("writesToDevice", out var w) && w.GetBoolean()));

        actions.ShouldBe([("sniff", false), ("testMapping", false), ("publish", true), ("stats", false)]);
        var (connector, _) = await ConnectorAsync(1);
        var unknown = await RunAsync(connector, "nope", new { });
        unknown.IsSuccess.ShouldBeFalse();
    }

    [Theory]
    [InlineData("en")]
    [InlineData("fr")]
    [InlineData("ar")]
    public async Task MQTT_U_022_Every_diagnostics_message_and_action_is_translated(string language)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "global.json")))
        {
            root = root.Parent!;
        }

        var path = Path.Combine(root.FullName, "src", "integrations", "Watchpoint.Integration.Mqtt", "i18n", language + ".json");
        using var bundle = JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct));
        var mqtt = bundle.RootElement.GetProperty("packages").GetProperty("watchpoint").GetProperty("integration").GetProperty("mqtt");

        string[] actions = ["sniff", "testMapping", "publish", "stats"];
        foreach (var key in MqttMessages.All.Concat(actions.Select(a => "diagnostics.actions." + a)))
        {
            var node = mqtt;
            foreach (var part in key.Split('.'))
            {
                node.TryGetProperty(part, out node).ShouldBeTrue($"{language}: {key}");
            }

            node.GetString().ShouldNotBeNullOrWhiteSpace();
        }
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static Task<Result<ConnectorMessage>> RunAsync(MqttConnector connector, string action, object args) =>
        ((IDiagnostics)connector).RunActionAsync(action, JsonSerializer.SerializeToElement(args), Ct).AsTask();

    private static ConnectorMessage Succeeded(Result<ConnectorMessage> result)
    {
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value + " " + result.Error.DeveloperDetail);
        return result.Value;
    }

    private static async Task InjectAsync(MqttConnector connector, string topic, string payload)
    {
        var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).Build();
        await connector.ProcessApplicationMessageAsync(new MqttApplicationMessageReceivedEventArgs("c", message,
            new MQTTnet.Packets.MqttPublishPacket(), (_, _) => Task.CompletedTask));
    }

    private static async Task<(MqttConnector Connector, TestConnectorContext Context)> ConnectorAsync(int port, int maxMessagesPerSecond = 5000,
        string? username = null, string? password = null, TestLogCollector? logs = null, TimeSpan? testWindow = null)
    {
        var settings = JsonSerializer.SerializeToElement(new
        {
            host = "127.0.0.1",
            port,
            allowPlain = true,
            tls = new { enabled = false },
            maxMessagesPerSecond,
            auth = new { username },
            mappings = new object[]
            {
                new { id = "r1", topic = "sensors/{id}/temp", device = new { nativeId = "{id}" }, payload = new { format = "number" }, property = "measurement.value" },
            },
        });
        var secrets = password is null ? null : new Dictionary<string, string> { ["password"] = password };
        var context = new TestConnectorContext(settings, TestTime.CreateProvider(), secrets, logs is null ? null : new TestLoggerFactory(logs));
        var connector = testWindow is { } window ? new MqttConnector { TestWindow = window } : new MqttConnector();
        (await connector.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue();
        return (connector, context);
    }

    [Fact]
    public async Task MQTT_U_037_The_protocol_trace_shows_packets_both_ways_and_never_the_password()
    {
        const string secret = "s3cr3t-trace-pa55word";
        await using var broker = await Broker.StartAsync("user-1", secret);
        var logs = new TestLogCollector();
        var (connector, context) = await ConnectorAsync(broker.Port, username: "user-1", password: secret, logs: logs);
        await using (connector)
        {
            await connector.StartAsync(Ct);
            await Eventually.UntilAsync(() => Trace().Any(l => l.Contains("SUBACK", StringComparison.Ordinal)), because: "subscribed", ct: Ct);

            // Devices and brokers echo what they were given; one echo sits across the cut of the excerpt.
            await broker.PublishAsync("sensors/s1/temp", "echo " + secret);
            await broker.PublishAsync("sensors/s1/temp", new string('x', RedactionExtensions.MaxExcerpt - 5) + secret);
            await Eventually.UntilAsync(() => Trace().Count(l => l.Contains("PUBLISH sensors/s1/temp", StringComparison.Ordinal)) == 2, because: "both traced", ct: Ct);
            (await connector.RunActionAsync(MqttConnector.PublishAction,
                JsonSerializer.SerializeToElement(new { topic = "out/1", payload = "say " + secret }), Ct)).IsSuccess.ShouldBeTrue();
            await connector.StopAsync(Ct);
        }

        var lines = Trace();
        foreach (var expected in new[] { "CONNECT 127.0.0.1", "CONNACK", "SUBSCRIBE sensors/+/temp", "echo ***", "PUBLISH out/1", "say ***", "PUBLISH result", "DISCONNECT" })
        {
            lines.ShouldContain(l => l.Contains(expected, StringComparison.Ordinal), expected);
        }

        lines.ShouldAllBe(l => !l.Contains("s3cr3t", StringComparison.Ordinal) && !l.Contains("user-1", StringComparison.Ordinal));
        var leaks = new TestSecretLeakDetector();
        leaks.Register(secret);
        leaks.AssertNoLeak(logs);

        List<string> Trace() => [.. logs.Entries.Where(e => e.Level == LogLevel.Trace).Select(e => e.RenderedMessage)];
    }

    [Fact]
    public async Task MQTT_U_052_The_connection_test_says_how_much_it_heard()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port, testWindow: TimeSpan.FromSeconds(3));
        await using (connector)
        {
            var running = connector.TestAsync(Ct).AsTask();
            await broker.SubscribedAsync("sensors/+/temp");
            await broker.PublishAsync("sensors/s1/temp", "1");
            await broker.PublishAsync("sensors/s1/temp", "2");
            await broker.PublishAsync("sensors/s2/temp", "3");
            await broker.PublishAsync("other/s3", "not asked for");

            var test = await running;
            test.Success.ShouldBeTrue();
            test.Message.ShouldNotBeNull().Key.ShouldBe("messages.test.received");
            (test.Message.Args["messages"], test.Message.Args["topics"], test.Message.Args["seconds"]).ShouldBe((3, 2, 3));
            await broker.DisconnectedAsync();
        }
    }

    [Fact]
    public async Task MQTT_U_053_A_connection_test_that_hears_nothing_succeeds_and_says_so()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port, testWindow: TimeSpan.FromMilliseconds(200));
        await using (connector)
        {
            var test = await connector.TestAsync(Ct);

            test.Success.ShouldBeTrue();
            test.Message.ShouldNotBeNull().Key.ShouldBe("messages.test.nothing");
        }
    }

    [Fact]
    public async Task MQTT_U_054_A_connection_test_whose_subscription_is_refused_fails_and_names_the_topic()
    {
        await using var broker = await Broker.StartAsync(refused: "sensors/+/temp");
        var (connector, _) = await ConnectorAsync(broker.Port);
        await using (connector)
        {
            var test = await connector.TestAsync(Ct);

            (test.Success, test.Failure).ShouldBe((false, FailureCategory.AuthenticationFailed));
            test.Message.ShouldNotBeNull().Key.ShouldBe("messages.connection.subscriptionRefused");
            test.Message.Args["topics"].ShouldBe("sensors/+/temp");
        }
    }

    [Fact]
    public async Task MQTT_U_038_Stopping_disconnects_from_the_broker_although_a_message_is_still_being_processed()
    {
        await using var broker = await Broker.StartAsync();
        var (connector, _) = await ConnectorAsync(broker.Port);
        await using (connector)
        {
            await connector.StartAsync(Ct);
            await Eventually.UntilAsync(() => broker.Connections.Count == 1, because: "connected", ct: Ct);

            // A message whose acknowledgement never ends.
            var processing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var message = new MqttApplicationMessageBuilder().WithTopic("sensors/s1/temp").WithPayload("1")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build();
            await connector.ReceiveAsync(new MqttApplicationMessageReceivedEventArgs("c", message, new MQTTnet.Packets.MqttPublishPacket(), (_, _) =>
            {
                processing.TrySetResult();
                return new TaskCompletionSource().Task;
            }));
            await processing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            await connector.StopAsync(new CancellationToken(canceled: true));

            await Eventually.UntilAsync(() => broker.Disconnections.Count == 1, because: "the client left the broker", ct: Ct);
        }
    }

    /// <summary>An in-process broker that records who connects, what they subscribe to and what they publish.</summary>
    private sealed class Broker : IAsyncDisposable
    {
        private readonly MqttServer _server;
        private readonly ConcurrentQueue<string> _connections = new();
        private readonly ConcurrentQueue<bool> _cleanSessions = new();
        private readonly ConcurrentQueue<string> _disconnections = new();
        private readonly ConcurrentQueue<string> _subscriptions = new();
        private readonly ConcurrentQueue<MqttApplicationMessage> _published = new();

        private Broker(MqttServer server, int port)
        {
            _server = server;
            Port = port;
        }

        public int Port { get; }

        public IReadOnlyList<string> Connections => [.. _connections];

        public IReadOnlyList<bool> CleanSessions => [.. _cleanSessions];

        public IReadOnlyList<string> Disconnections => [.. _disconnections];

        public ConcurrentQueue<MqttApplicationMessage> Published => _published;

        public static async Task<Broker> StartAsync(string? username = null, string? password = null, string? refused = null)
        {
            var port = TestPorts.Free();
            var server = new MqttFactory().CreateMqttServer(new MqttServerOptionsBuilder()
                .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
                .WithDefaultEndpointBoundIPV6Address(IPAddress.None).WithDefaultEndpointPort(port).WithMaxPendingMessagesPerClient(5000).Build());
            var broker = new Broker(server, port);
            server.ValidatingConnectionAsync += e =>
            {
                if (username is not null && (e.UserName != username || e.Password != password))
                {
                    e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
                }
                else
                {
                    broker._cleanSessions.Enqueue(e.CleanSession != false);
                }

                return Task.CompletedTask;
            };
            server.ClientConnectedAsync += e =>
            {
                broker._connections.Enqueue(e.ClientId);
                return Task.CompletedTask;
            };
            server.ClientDisconnectedAsync += e =>
            {
                broker._disconnections.Enqueue(e.ClientId);
                return Task.CompletedTask;
            };
            server.ClientSubscribedTopicAsync += e =>
            {
                broker._subscriptions.Enqueue(e.TopicFilter.Topic);
                return Task.CompletedTask;
            };
            server.InterceptingSubscriptionAsync += e =>
            {
                if (e.TopicFilter.Topic == refused)
                {
                    e.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
                }

                return Task.CompletedTask;
            };
            server.InterceptingPublishAsync += e =>
            {
                if (!string.IsNullOrEmpty(e.ClientId))
                {
                    broker._published.Enqueue(e.ApplicationMessage);
                }

                return Task.CompletedTask;
            };
            await server.StartAsync();
            return broker;
        }

        public Task SubscribedAsync(string filter) =>
            Eventually.UntilAsync(() => _subscriptions.Contains(filter), because: "subscribed to " + filter, ct: Ct);

        public Task DisconnectedAsync() =>
            Eventually.UntilAsync(() => _disconnections.Count == _connections.Count, because: "the sniffer disconnected", ct: Ct);

        public Task PublishAsync(string topic, string payload, MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtMostOnce) =>
            _server.InjectApplicationMessage(new InjectedMqttApplicationMessage(new MqttApplicationMessageBuilder()
                .WithTopic(topic).WithPayload(payload).WithQualityOfServiceLevel(qos).Build())
            { SenderClientId = string.Empty }, Ct);

        public async ValueTask DisposeAsync()
        {
            await _server.StopAsync();
            _server.Dispose();
        }
    }
}
