using System.Globalization;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Mqtt.Commands;
using Watchpoint.Integration.Mqtt.Mapping;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Mqtt.Tests;

public sealed class MqttUnitTests
{
    internal static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Could not find repository root containing global.json.");
    }

    [Fact]
    public void MQTT_U_001_JsonPathLite_root_evaluation()
    {
        using var doc = JsonDocument.Parse("""{"name": "sensor-1", "value": 42.5}""");
        var ok = JsonPathLite.TryEvaluate(doc.RootElement, "$", out var res);
        ok.ShouldBeTrue();
        res.ValueKind.ShouldBe(JsonValueKind.Object);
    }

    [Fact]
    public void MQTT_U_002_JsonPathLite_property_access()
    {
        using var doc = JsonDocument.Parse("""{"sensor": {"temperature": 23.4}}""");
        var ok = JsonPathLite.TryEvaluate(doc.RootElement, "$.sensor.temperature", out var res);
        ok.ShouldBeTrue();
        res.GetDouble().ShouldBe(23.4);
    }

    [Fact]
    public void MQTT_U_003_JsonPathLite_array_indexing()
    {
        using var doc = JsonDocument.Parse("""{"readings": [10, 20, 30]}""");
        var ok = JsonPathLite.TryEvaluate(doc.RootElement, "$.readings[1]", out var res);
        ok.ShouldBeTrue();
        res.GetInt32().ShouldBe(20);
    }

    [Fact]
    public void MQTT_U_004_JsonPathLite_bracket_property_access()
    {
        using var doc = JsonDocument.Parse("""{"device.name": "gateway-01"}""");
        var ok = JsonPathLite.TryEvaluate(doc.RootElement, "$['device.name']", out var res);
        ok.ShouldBeTrue();
        res.GetString().ShouldBe("gateway-01");
    }

    [Fact]
    public void MQTT_U_005_TopicPattern_parse_and_extract_subscription_filter()
    {
        var ok = TopicPattern.TryParse("sensors/{location}/{deviceId}/temp", out var pattern, out var err);
        ok.ShouldBeTrue();
        pattern.ShouldNotBeNull();
        pattern.SubscriptionFilter.ShouldBe("sensors/+/+/temp");
        pattern.CaptureNames.ShouldBe(["location", "deviceId"]);
    }

    [Fact]
    public void MQTT_U_006_TopicPattern_multilevel_wildcard_must_be_last()
    {
        var okBad = TopicPattern.TryParse("sensors/{rest*}/invalid", out _, out var errBad);
        okBad.ShouldBeFalse();
        errBad.ShouldNotBeNull();

        var okGood = TopicPattern.TryParse("sensors/{prefix}/{rest*}", out var pattern, out var errGood);
        okGood.ShouldBeTrue();
        pattern!.SubscriptionFilter.ShouldBe("sensors/+/#");
    }

    [Fact]
    public void MQTT_U_007_TopicPattern_matching_and_capture_extraction()
    {
        _ = TopicPattern.TryParse("site/{siteId}/device/{deviceId}/state", out var pattern, out _);
        var match = pattern!.TryMatch("site/bldg-1/device/dev-99/state", out var captures);

        match.ShouldBeTrue();
        captures.ShouldNotBeNull();
        captures["siteId"].ShouldBe("bldg-1");
        captures["deviceId"].ShouldBe("dev-99");
    }

    [Fact]
    public void MQTT_U_008_TopicTrie_routing_exact_and_wildcards()
    {
        var trie = new TopicTrie<string>();
        _ = TopicPattern.TryParse("a/b/c", out var p1, out _);
        _ = TopicPattern.TryParse("a/{param}/c", out var p2, out _);
        _ = TopicPattern.TryParse("a/{rest*}", out var p3, out _);

        trie.Add(p1!, "rule1");
        trie.Add(p2!, "rule2");
        trie.Add(p3!, "rule3");

        var matches = trie.Match("a/b/c");
        matches.ShouldContain("rule1");
        matches.ShouldContain("rule2");
        matches.ShouldContain("rule3");
    }

    [Fact]
    public void MQTT_U_009_PayloadDecoder_json_number_scaling_and_offset()
    {
        _ = TopicPattern.TryParse("test", out var p, out _);
        var rule = new MappingRule
        {
            Id = "r1",
            Pattern = p!,
            PayloadFormat = PayloadFormat.Json,
            ValuePath = "$.val",
            Scale = 0.1,
            Offset = 5.0
        };

        var payload = System.Text.Encoding.UTF8.GetBytes("""{"val": 100}""");
        var ok = PayloadDecoder.TryDecode(payload, rule, out var val, out _, out _, out _);

        ok.ShouldBeTrue();
        val.AsDecimal().ShouldBe(15m);
    }

    [Fact]
    public void MQTT_U_010_PayloadDecoder_boolean_custom_mapping()
    {
        _ = TopicPattern.TryParse("test", out var p, out _);
        var rule = new MappingRule
        {
            Id = "r1",
            Pattern = p!,
            PayloadFormat = PayloadFormat.Boolean,
            TrueValue = "OPEN",
            FalseValue = "CLOSED"
        };

        var okOpen = PayloadDecoder.TryDecode(System.Text.Encoding.UTF8.GetBytes("OPEN"), rule, out var valOpen, out _, out _, out _);
        okOpen.ShouldBeTrue();
        valOpen.AsBool().ShouldBeTrue();

        var okClosed = PayloadDecoder.TryDecode(System.Text.Encoding.UTF8.GetBytes("CLOSED"), rule, out var valClosed, out _, out _, out _);
        okClosed.ShouldBeTrue();
        valClosed.AsBool().ShouldBeFalse();
    }

    [Fact]
    public void MQTT_U_011_PayloadDecoder_enum_dictionary_mapping()
    {
        _ = TopicPattern.TryParse("test", out var p, out _);
        var rule = new MappingRule
        {
            Id = "r1",
            Pattern = p!,
            PayloadFormat = PayloadFormat.Json,
            ValuePath = "$.status",
            MapEnum = new Dictionary<string, string>
            {
                ["0"] = "normal",
                ["1"] = "alarm"
            }
        };

        var ok = PayloadDecoder.TryDecode(System.Text.Encoding.UTF8.GetBytes("""{"status": "1"}"""), rule, out var val, out _, out _, out _);
        ok.ShouldBeTrue();
        val.AsString().ShouldBe("alarm");
    }

    [Fact]
    public void MQTT_U_012_PayloadDecoder_timestamp_parsing_iso8601_and_unix()
    {
        _ = TopicPattern.TryParse("test", out var p, out _);
        var ruleUnix = new MappingRule
        {
            Id = "r1",
            Pattern = p!,
            PayloadFormat = PayloadFormat.Json,
            ValuePath = "$.v",
            TimestampPath = "$.ts",
            TimestampFormat = "unixS"
        };

        var payload = System.Text.Encoding.UTF8.GetBytes("""{"v": 1, "ts": 1700000000}""");
        var ok = PayloadDecoder.TryDecode(payload, ruleUnix, out _, out var dt, out _, out _);
        ok.ShouldBeTrue();
        dt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1700000000));
    }

    [Fact]
    public async Task MQTT_U_013_Availability_topic_settings_and_offline_behavior()
    {
        var settingsEl = JsonSerializer.SerializeToElement(new
        {
            host = "localhost",
            allowPlain = true,
            tls = new { enabled = false },
            availability = new
            {
                topic = "gateway/status",
                onlinePayload = "ONLINE",
                offlinePayload = "OFFLINE"
            },
            mappings = new object[]
            {
                new { id = "r1", topic = "sensors/{id}/temp", property = "temperature" }
            }
        });

        var time = TestTime.CreateProvider();
        var context = new TestConnectorContext(settingsEl, time);
        var connector = new MqttConnector();
        var initRes = await connector.InitializeAsync(context, CancellationToken.None);
        initRes.IsSuccess.ShouldBeTrue();

        var msgOnline = new MqttApplicationMessageBuilder()
            .WithTopic("gateway/status")
            .WithPayload("ONLINE")
            .Build();
        var packet = new MQTTnet.Packets.MqttPublishPacket();
        var argsOnline = new MqttApplicationMessageReceivedEventArgs("c1", msgOnline, packet, (e, t) => Task.CompletedTask);
        await connector.ProcessApplicationMessageAsync(argsOnline);

        context.Sink.ServerHealths.Any(sh => sh.ServerNativeId == "broker" && sh.Connectivity == Connectivity.Online).ShouldBeTrue();

        var msgOffline = new MqttApplicationMessageBuilder()
            .WithTopic("gateway/status")
            .WithPayload("OFFLINE")
            .Build();
        var argsOffline = new MqttApplicationMessageReceivedEventArgs("c1", msgOffline, packet, (e, t) => Task.CompletedTask);
        await connector.ProcessApplicationMessageAsync(argsOffline);

        context.Sink.ServerHealths.Any(sh => sh.ServerNativeId == "broker" && sh.Connectivity == Connectivity.Unknown).ShouldBeTrue();
    }

    [Fact]
    public async Task MQTT_U_014_Rate_limiting_and_flooding()
    {
        var settingsEl = JsonSerializer.SerializeToElement(new
        {
            host = "localhost",
            allowPlain = true,
            tls = new { enabled = false },
            maxMessagesPerSecond = 2,
            mappings = new object[]
            {
                new { id = "r_state", topic = "site/{id}/val", property = "measurement.value", payload = new { format = "number" } },
                new { id = "r_event", topic = "site/{id}/alert", @event = "alarm", payload = new { format = "json" } }
            }
        });

        var time = TestTime.CreateProvider();
        var context = new TestConnectorContext(settingsEl, time);
        var connector = new MqttConnector();
        var initRes = await connector.InitializeAsync(context, CancellationToken.None);
        initRes.IsSuccess.ShouldBeTrue();

        var packet = new MQTTnet.Packets.MqttPublishPacket();

        for (int i = 1; i <= 2; i++)
        {
            var msg = new MqttApplicationMessageBuilder().WithTopic("site/d1/val").WithPayload(i.ToString(CultureInfo.InvariantCulture)).Build();
            await connector.ProcessApplicationMessageAsync(new MqttApplicationMessageReceivedEventArgs("c1", msg, packet, (e, t) => Task.CompletedTask));
        }
        context.Sink.Properties.Count.ShouldBe(2);

        var msgCoalesced = new MqttApplicationMessageBuilder().WithTopic("site/d1/val").WithPayload("30").Build();
        await connector.ProcessApplicationMessageAsync(new MqttApplicationMessageReceivedEventArgs("c1", msgCoalesced, packet, (e, t) => Task.CompletedTask));
        context.Sink.Properties.Count.ShouldBe(2);

        for (int i = 1; i <= 10; i++)
        {
            var msg = new MqttApplicationMessageBuilder().WithTopic("site/d1/alert").WithPayload("{}").Build();
            await connector.ProcessApplicationMessageAsync(new MqttApplicationMessageReceivedEventArgs("c1", msg, packet, (e, t) => Task.CompletedTask));
        }

        context.Health.Status.ShouldBe(ConnectionStatus.Degraded);
    }

    [Fact]
    public async Task MQTT_U_015_Manual_acknowledgement_ordering_unit_test()
    {
        var settingsEl = JsonSerializer.SerializeToElement(new
        {
            host = "localhost",
            allowPlain = true,
            tls = new { enabled = false },
            mappings = new object[]
            {
                new
                {
                    id = "r_ack",
                    topic = "sensors/{id}/temp",
                    qos = 1,
                    device = new { nativeId = "{id}" },
                    payload = new { format = "number" },
                    property = "measurement.value"
                }
            }
        });

        var time = TestTime.CreateProvider();
        var context = new TestConnectorContext(settingsEl, time);
        var connector = new MqttConnector();
        var initRes = await connector.InitializeAsync(context, CancellationToken.None);
        initRes.IsSuccess.ShouldBeTrue();

        var ackCalled = false;
        var flushCountAtAck = 0;

        var msg = new MqttApplicationMessageBuilder()
            .WithTopic("sensors/s1/temp")
            .WithPayload("24.5")
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();

        var packet = new MQTTnet.Packets.MqttPublishPacket();
        var args = new MqttApplicationMessageReceivedEventArgs("client1", msg, packet, (e, t) =>
        {
            ackCalled = true;
            flushCountAtAck = context.Sink.FlushCount;
            return Task.CompletedTask;
        });

        await connector.ProcessApplicationMessageAsync(args);

        args.AutoAcknowledge.ShouldBeFalse();
        ackCalled.ShouldBeTrue();
        flushCountAtAck.ShouldBeGreaterThan(0, "Acknowledge must only be sent after the sink flush has completed");
    }

    [Fact]
    public async Task MQTT_U_050_A_device_gets_the_attributes_of_its_rule_and_the_place_it_names_also_after_a_restart()
    {
        static MappingRule Rule(int alarmAbove) => RuleValidator.ParseRule(JsonSerializer.SerializeToElement(new
        {
            id = "temperature",
            topic = "site/{building}/{deviceId}/temperature",
            device = new
            {
                nativeId = "{deviceId}",
                type = "generic.analog-input",
                locationHint = "{building}",
                attributes = new { unit = "°C", source = "of {building}", warningAbove = 30.5, alarmAbove, spare = true },
            },
            payload = new { format = "number" },
            property = "measurement.value",
        })).Value;

        var time = TestTime.CreateProvider();
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { }), time);
        var inventory = new DynamicInventory(context);
        inventory.TryTrackDevice("s1", Rule(40), new() { ["building"] = "Building A", ["deviceId"] = "s1" }, out _).ShouldBeTrue();
        time.Advance(TimeSpan.FromSeconds(2.5));

        var attributes = context.Sink.InventoryChanges.Single().Devices.Single().VendorAttributes;
        attributes.ShouldBe(new Dictionary<string, WpValue>
        {
            ["unit"] = WpValue.String("°C"),
            ["source"] = WpValue.String("of Building A"),
            ["warningAbove"] = WpValue.Decimal(30.5m),
            ["alarmAbove"] = WpValue.Int(40),
            ["spare"] = WpValue.Bool(true),
            ["suggestedLocation"] = WpValue.String("Building A"),
        }, ignoreOrder: true);

        // The rule was changed meanwhile: the known device follows it.
        var next = new DynamicInventory(context);
        await next.RestoreAsync([Rule(45)], TestContext.Current.CancellationToken);
        var restored = next.GetAllDevices().Single().VendorAttributes;
        restored["alarmAbove"].ShouldBe(WpValue.Int(45));
        restored["suggestedLocation"].ShouldBe(WpValue.String("Building A"));
    }

    [Theory]
    [InlineData("""{ "range": { "min": 1 } }""", "/device/attributes/range")]
    [InlineData("""{ "unit": null }""", "/device/attributes/unit")]
    [InlineData("""["unit"]""", "/device/attributes")]
    public void MQTT_U_051_An_attribute_that_is_no_single_value_is_refused_with_its_path(string attributes, string path)
    {
        using var rule = JsonDocument.Parse($$"""{ "id": "r", "topic": "a/{id}", "property": "p.v", "device": { "nativeId": "{id}", "attributes": {{attributes}} } }""");

        RuleValidator.ParseRule(rule.RootElement).Error.FieldErrors!.Single().Path.ShouldBe(path);
    }

    [Fact]
    public async Task MQTT_U_016_DynamicInventory_debouncing_and_persisting()
    {
        var time = TestTime.CreateProvider();
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { }), time);
        var inventory = new DynamicInventory(context);

        _ = TopicPattern.TryParse("sensors/{id}/state", out var p, out _);
        var rule = new MappingRule
        {
            Id = "r1",
            Pattern = p!,
            DeviceTypeTemplate = "generic.sensor",
            PayloadFormat = PayloadFormat.Text
        };

        inventory.TryTrackDevice("dev-1", rule, new Dictionary<string, string> { ["id"] = "dev-1" }, out _);
        context.Sink.InventoryChanges.Count.ShouldBe(0);

        time.Advance(TimeSpan.FromSeconds(2.5));

        context.Sink.InventoryChanges.Count.ShouldBe(1);
        var storeBytes = await context.Store.GetAsync("inventory", CancellationToken.None);
        storeBytes.ShouldNotBeNull();
        System.Text.Encoding.UTF8.GetString(storeBytes).ShouldContain("dev-1");
    }

    [Fact]
    public void MQTT_U_017_DynamicInventory_max_devices_limit()
    {
        var time = TestTime.CreateProvider();
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { }), time);
        var inventory = new DynamicInventory(context, maxDevices: 2);

        _ = TopicPattern.TryParse("sensors/{id}/state", out var p, out _);
        var rule = new MappingRule
        {
            Id = "r1",
            Pattern = p!,
            DeviceTypeTemplate = "sensor",
            PayloadFormat = PayloadFormat.Text
        };

        inventory.TryTrackDevice("d1", rule, new Dictionary<string, string>(), out _).ShouldBeTrue();
        inventory.TryTrackDevice("d2", rule, new Dictionary<string, string>(), out _).ShouldBeTrue();
        inventory.TryTrackDevice("d3", rule, new Dictionary<string, string>(), out var d3).ShouldBeFalse();
        d3.ShouldBeNull();
    }

    [Fact]
    public void MQTT_U_018_PublishMapper_substitutions_and_qos()
    {
        var cmdMapping = new CommandRuleMapping
        {
            CommandName = "turnOn",
            PublishTopicTemplate = "cmd/{siteId}/{deviceId}/set",
            Qos = 2,
            Retain = true,
            PayloadTemplate = """{"action": "{action}", "time": "{timestamp.s}"}"""
        };

        var captures = new Dictionary<string, string> { ["siteId"] = "bldg-A", ["deviceId"] = "light-42" };
        var parameters = new Dictionary<string, object?> { ["action"] = "ON" };
        var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);

        var msg = PublishMapper.BuildMessage(cmdMapping, captures, parameters, now);

        msg.Topic.ShouldBe("cmd/bldg-A/light-42/set");
        msg.QualityOfServiceLevel.ShouldBe(MqttQualityOfServiceLevel.ExactlyOnce);
        msg.Retain.ShouldBeTrue();
        var payload = System.Text.Encoding.UTF8.GetString(msg.PayloadSegment);
        payload.ShouldContain("\"action\": \"ON\"");
        payload.ShouldContain("\"time\": \"1700000000\"");
    }

    [Fact]
    public void MQTT_U_019_RuleValidator_rejects_missing_target()
    {
        var json = """
        {
            "id": "bad_rule",
            "topic": "sensors/+/val"
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var res = RuleValidator.ParseRule(doc.RootElement);

        res.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void MQTT_U_020_RuleValidator_rejects_both_property_and_event()
    {
        var json = """
        {
            "id": "bad_rule",
            "topic": "sensors/+/val",
            "property": "measurement.value",
            "event": "alert"
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var res = RuleValidator.ParseRule(doc.RootElement);

        res.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task MQTT_U_021_DescribeAsync_reflects_discovered_devices_and_commands()
    {
        var settingsEl = JsonSerializer.SerializeToElement(new
        {
            host = "localhost",
            allowPlain = true,
            tls = new { enabled = false },
            mappings = new object[]
            {
                new
                {
                    id = "r_state",
                    topic = "relays/{id}/state",
                    device = new
                    {
                        nativeId = "{id}",
                        type = "generic.binary-output"
                    },
                    property = "switchable.state"
                }
            }
        });

        var time = TestTime.CreateProvider();
        var context = new TestConnectorContext(settingsEl, time);
        var connector = new MqttConnector();
        await connector.InitializeAsync(context, CancellationToken.None);

        var msg = new MqttApplicationMessageBuilder().WithTopic("relays/r1/state").WithPayload("true").Build();
        var packet = new MQTTnet.Packets.MqttPublishPacket();
        await connector.ProcessApplicationMessageAsync(new MqttApplicationMessageReceivedEventArgs("c1", msg, packet, (e, t) => Task.CompletedTask));

        var desc = await connector.DescribeAsync(CancellationToken.None);
        desc.Devices.Any(d => d.NativeId == "r1").ShouldBeTrue();
    }

    [Fact]
    public void MQTT_U_022_Package_manifest_and_staged_validation()
    {
        var repoRoot = FindRepoRoot();
        var pkgPath = Path.Combine(repoRoot, "src", "integrations", "Watchpoint.Integration.Mqtt");
        var typesPath = Path.Combine(repoRoot, "types");
        var asmPath = typeof(MqttConnector).Assembly.Location;

        var stagedDir = PackageStager.Stage(pkgPath, asmPath);
        try
        {
            var wptypesType = Type.GetType("Watchpoint.Wptypes.WptypesCli, wptypes");
            wptypesType.ShouldNotBeNull();
            var runMethod = wptypesType.GetMethod("Run", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            runMethod.ShouldNotBeNull();

            using var output = new StringWriter();
            using var error = new StringWriter();
            var exitCode = (int)runMethod.Invoke(null, [new[] { "validate", stagedDir, "--with", typesPath, "--strict-i18n" }, output, error])!;
            exitCode.ShouldBe(0, output.ToString() + error.ToString());
        }
        finally
        {
            Directory.Delete(stagedDir, true);
        }
    }

    [Fact]
    public async Task MQTT_U_023_A_held_message_is_acknowledged_when_settled_and_delays_no_other()
    {
        var (connector, sink) = await AckConnectorAsync();
        var acked = new System.Collections.Concurrent.ConcurrentQueue<ushort>();
        sink.Hold(new DeviceKey("broker", "new"));

        // The handler returns at once, else MQTTnet would not hand over the next message.
        await connector.ProcessApplicationMessageAsync(Message("new", 1, acked)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await connector.ProcessApplicationMessageAsync(Message("known", 2, acked)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await connector.ProcessApplicationMessageAsync(Message("new", 3, acked, qos: 2)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        acked.ToArray().ShouldBe([(ushort)2], "a crash now loses the held messages: the broker must keep them");

        // Imported, or dropped as unknown when the hold ends: either way the broker may forget them.
        sink.Settle(new DeviceKey("broker", "new"));
        await Eventually.UntilAsync(() => acked.Count == 3, because: "settled", ct: TestContext.Current.CancellationToken);
        acked.Order().ShouldBe([(ushort)1, (ushort)2, (ushort)3]);
    }

    [Fact]
    public async Task MQTT_U_024_A_message_is_not_acknowledged_when_the_connection_stops_first()
    {
        var (connector, sink) = await AckConnectorAsync();
        var acked = new System.Collections.Concurrent.ConcurrentQueue<ushort>();
        sink.Hold(new DeviceKey("broker", "new"));
        await connector.ProcessApplicationMessageAsync(Message("new", 1, acked)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        sink.Close();
        await connector.ProcessApplicationMessageAsync(Message("known", 2, acked)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await Eventually.UntilAsync(() => connector.WaitingAcknowledgements == 0, because: "nothing waits any more", ct: TestContext.Current.CancellationToken);
        acked.ShouldBeEmpty("the closed sink dropped both");
    }

    [Fact]
    public async Task MQTT_U_025_Waiting_acknowledgements_leave_room_in_the_brokers_in_flight_window()
    {
        var (connector, sink) = await AckConnectorAsync();
        var acked = new System.Collections.Concurrent.ConcurrentQueue<ushort>();
        ushort id = 0;
        for (var device = 0; device < 5; device++)
        {
            sink.Hold(new DeviceKey("broker", "new" + device));
            for (var i = 0; i < HeldAcknowledgements.MaxPerTopic + 1; i++)
            {
                await connector.ProcessApplicationMessageAsync(Message("new" + device, ++id, acked));
            }
        }

        connector.WaitingAcknowledgements.ShouldBe(HeldAcknowledgements.MaxWaiting);
        acked.Count.ShouldBe(id - HeldAcknowledgements.MaxWaiting, "beyond the limit a message is acknowledged although it is held");
        acked.First().ShouldBe((ushort)(HeldAcknowledgements.MaxPerTopic + 1), "one device cannot take all the room");
        HeldAcknowledgements.MaxWaiting.ShouldBeLessThan(20, "mosquitto sends at most 20 unacknowledged messages by default");
    }

    [Fact]
    public async Task MQTT_U_026_A_redelivery_of_a_held_message_is_acknowledged_but_not_reported_again()
    {
        var (connector, sink) = await AckConnectorAsync();
        var first = new System.Collections.Concurrent.ConcurrentQueue<ushort>();
        var second = new System.Collections.Concurrent.ConcurrentQueue<ushort>();
        var device = new DeviceKey("broker", "new");
        sink.Hold(device);
        await connector.ProcessApplicationMessageAsync(Message("new", 1, first));
        await connector.ProcessApplicationMessageAsync(Message("new", 2, first));
        await connector.ProcessApplicationMessageAsync(Message("new", 3, first));

        // The link drops and comes back while the sink still holds them; the broker kept the session.
        connector.OnConnecting();
        await connector.ProcessApplicationMessageAsync(Message("new", 1, second, dup: true));
        connector.OnConnected(sessionPresent: true);
        sink.Properties.Count.ShouldBe(3, "message 1 is still held: reported once");

        sink.Settle(device);
        await Eventually.UntilAsync(() => second.Count == 1, because: "acknowledged on the new link", ct: TestContext.Current.CancellationToken);
        first.ShouldBeEmpty("their link is gone");

        // Settled before its redelivery arrives: acknowledged at once. Each message settles on its own, so wait for 2 and 3.
        await Eventually.UntilAsync(() => connector.SettledForRedelivery == 2, because: "messages 2 and 3 are settled", ct: TestContext.Current.CancellationToken);
        await connector.ProcessApplicationMessageAsync(Message("new", 2, second, dup: true));
        second.ToArray().ShouldBe([(ushort)1, (ushort)2]);
        sink.Properties.Count.ShouldBe(3);

        // The same packet id with another content or without DUP is another message.
        await connector.ProcessApplicationMessageAsync(Message("new", 3, second, payload: "99"));
        sink.Properties.Count.ShouldBe(4);

        // A broker without the session starts its packet ids again: nothing is remembered.
        sink.Hold(device);
        await connector.ProcessApplicationMessageAsync(Message("new", 5, first));
        connector.OnConnecting();
        connector.OnConnected(sessionPresent: false);
        await connector.ProcessApplicationMessageAsync(Message("new", 5, second, dup: true));
        sink.Properties.Count.ShouldBe(6);
    }

    [Fact]
    public async Task MQTT_U_034_The_queue_of_incoming_messages_drops_the_oldest_QoS_0_only()
    {
        var release = new TaskCompletionSource();
        var processed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var dropped = 0;
        var queue = new IncomingQueue(async e =>
        {
            await release.Task;
            processed.Enqueue(e.ApplicationMessage.ConvertPayloadToString());
        }, maxMessages: 2, maxBytes: 1000, () => dropped++, _ => { });
        var acked = new System.Collections.Concurrent.ConcurrentQueue<ushort>();

        // The first is taken at once; the rest wait behind it.
        queue.Add(Message("s", 1, acked, payload: "first", qos: 0));
        await Eventually.UntilAsync(() => queue.Waiting == 0, because: "the first is being processed", ct: TestContext.Current.CancellationToken);
        queue.Add(Message("s", 2, acked, payload: "kept1", qos: 1));
        foreach (var payload in new[] { "a", "b", "c", "d" })
        {
            var message = Message("s", 3, acked, payload: payload, qos: 0);
            queue.Add(message);
            message.AutoAcknowledge.ShouldBeFalse();
        }

        queue.Add(Message("s", 4, acked, payload: "kept2", qos: 2));
        release.SetResult();
        await Eventually.UntilAsync(() => processed.Count == 5, because: "what was kept is processed", ct: TestContext.Current.CancellationToken);

        processed.ShouldBe(["first", "kept1", "c", "d", "kept2"]);
        dropped.ShouldBe(2);
    }

    [Fact]
    public async Task MQTT_U_035_The_queue_is_bounded_by_bytes_and_keeps_the_newest()
    {
        var release = new TaskCompletionSource();
        var processed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var queue = new IncomingQueue(async e =>
        {
            await release.Task;
            processed.Enqueue(e.ApplicationMessage.ConvertPayloadToString());
        }, maxMessages: 100, maxBytes: 6, () => { }, _ => { });
        var acked = new System.Collections.Concurrent.ConcurrentQueue<ushort>();

        queue.Add(Message("s", 0, acked, payload: "x", qos: 0));
        await Eventually.UntilAsync(() => queue.Waiting == 0, because: "the first is being processed", ct: TestContext.Current.CancellationToken);
        foreach (var payload in new[] { "aaaa", "bbbb", "cccccccccc" })
        {
            queue.Add(Message("s", 0, acked, payload: payload, qos: 0));
        }

        release.SetResult();
        await Eventually.UntilAsync(() => processed.Count == 2, because: "what was kept is processed", ct: TestContext.Current.CancellationToken);
        processed.ShouldBe(["x", "cccccccccc"]);
    }

    [Fact]
    public async Task MQTT_U_036_A_message_over_the_packet_limit_is_dropped_acknowledged_and_counted()
    {
        var (connector, sink) = await AckConnectorAsync(maxPacketBytes: 1024);
        var acked = new System.Collections.Concurrent.ConcurrentQueue<ushort>();

        await connector.ReceiveAsync(Message("s1", 7, acked, payload: new string('1', 1025)));
        await connector.ReceiveAsync(Message("s1", 8, acked, payload: new string('1', 1025)));

        acked.ShouldBe([(ushort)7, (ushort)8]);
        sink.Properties.ShouldBeEmpty();
        var items = await connector.GetDiagnosticsAsync(CancellationToken.None);
        items.Single(i => i.Id == "oversized").Value.ShouldBe(WpValue.Int(2));
        MqttSession.BuildClientOptions(connector.Settings, "c").MaximumPacketSize.ShouldBe(1024u);
    }

    private static async Task<(MqttConnector Connector, TestObservationSink Sink)> AckConnectorAsync(int? maxPacketBytes = null)
    {
        var settings = JsonSerializer.SerializeToElement(new
        {
            host = "localhost",
            allowPlain = true,
            maxPacketBytes = maxPacketBytes ?? 1024 * 1024,
            tls = new { enabled = false },
            mappings = new object[]
            {
                new { id = "r_ack", topic = "sensors/{id}/temp", qos = 1, device = new { nativeId = "{id}" }, payload = new { format = "number" }, property = "measurement.value" },
            },
        });
        var context = new TestConnectorContext(settings, TestTime.CreateProvider());
        var connector = new MqttConnector();
        (await connector.InitializeAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        return (connector, context.Sink);
    }

    private static MqttApplicationMessageReceivedEventArgs Message(string device, ushort packetId, System.Collections.Concurrent.ConcurrentQueue<ushort> acked,
        bool dup = false, string payload = "24.5", int qos = 1)
    {
        var message = new MqttApplicationMessageBuilder().WithTopic($"sensors/{device}/temp").WithPayload(payload)
            .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)qos).Build();
        message.Dup = dup;
        var packet = new MQTTnet.Packets.MqttPublishPacket { PacketIdentifier = packetId, Dup = dup };
        return new MqttApplicationMessageReceivedEventArgs("client1", message, packet, (_, _) =>
        {
            acked.Enqueue(packetId);
            return Task.CompletedTask;
        });
    }
}
