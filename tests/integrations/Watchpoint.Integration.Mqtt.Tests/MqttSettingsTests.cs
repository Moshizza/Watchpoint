using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MQTTnet;
using MQTTnet.Client;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Model.Documents;
using Xunit;

namespace Watchpoint.Integration.Mqtt.Tests;

public sealed class MqttSettingsTests
{
    /// <summary>Every field of C-MQTT §4, as a client of the API would send it.</summary>
    internal static JsonObject SpecSettings() => new()
    {
        ["host"] = "broker.example",
        ["port"] = 8883,
        ["protocolVersion"] = "5.0",
        ["allowPlain"] = false,
        ["tls"] = new JsonObject
        {
            ["enabled"] = true,
            ["mode"] = "system",
        },
        ["clientId"] = "watchpoint-hq",
        ["cleanSession"] = false,
        ["keepAlive"] = "PT1M",
        ["auth"] = new JsonObject { ["username"] = "watchpoint", ["clientCertificate"] = false },
        ["availability"] = new JsonObject { ["topic"] = "gateway/status", ["onlinePayload"] = "online", ["offlinePayload"] = "offline" },
        ["mappings"] = new JsonArray(new JsonObject { ["id"] = "r", ["topic"] = "site/{id}/temp", ["property"] = "measurement.value" }),
        ["maxMessagesPerSecond"] = 5000,
        ["maxDevices"] = 10000,
        ["staleAfter"] = "PT5M",
        ["deviceOfflineAfter"] = "PT10M",
    };

    internal static ParameterSchema Schema()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(MqttUnitTests.FindRepoRoot(), "src", "integrations",
            "Watchpoint.Integration.Mqtt", "settings", "mqtt.settings.json")));
        var parsed = ParameterSchema.Parse(document.RootElement);
        parsed.IsSuccess.ShouldBeTrue(parsed.IsSuccess ? "" : string.Join("; ", parsed.Error.ToString()));
        return parsed.Value;
    }

    /// <summary>The checks of the API and then the runtime's defaults (IRT §8): what a connector is really given.</summary>
    internal static JsonElement ThroughTheApi(JsonObject settings)
    {
        var schema = Schema();
        var sent = JsonSerializer.SerializeToElement(settings);
        schema.Validate(sent).Select(e => $"{e.Path} {e.Code}").ShouldBeEmpty();
        return schema.ApplyDefaults(sent);
    }

    private static JsonObject Minimal(params (string Name, JsonNode? Value)[] more)
    {
        var settings = new JsonObject
        {
            ["host"] = "broker.example",
            ["mappings"] = SpecSettings()["mappings"]!.DeepClone(),
        };
        foreach (var (name, value) in more)
        {
            settings[name] = value;
        }

        return settings;
    }

    private static async Task<(Kernel.Results.Result Result, MqttConnector Connector)> InitializeAsync(JsonElement settings)
    {
        var connector = new MqttConnector();
        var result = await connector.InitializeAsync(new TestConnectorContext(settings, TestTime.CreateProvider()), TestContext.Current.CancellationToken);
        return (result, connector);
    }

    [Fact]
    public async Task MQTT_U_027_The_settings_of_the_spec_pass_the_API_checks_and_reach_the_connector()
    {
        var (result, connector) = await InitializeAsync(ThroughTheApi(SpecSettings()));

        result.IsSuccess.ShouldBeTrue();
        var settings = connector.Settings;
        settings.Tls.Enabled.ShouldBeTrue();
        settings.Auth.Username.ShouldBe("watchpoint");
        settings.Availability!.OfflinePayload.ShouldBe("offline");
        settings.KeepAlive.ShouldBe(TimeSpan.FromMinutes(1));
        settings.DeviceOfflineAfter.ShouldBe(TimeSpan.FromMinutes(10));
        settings.StaleAfter.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task MQTT_U_028_The_defaults_of_the_schema_and_of_the_connector_agree()
    {
        var (_, bare) = await InitializeAsync(JsonSerializer.SerializeToElement(Minimal()));
        var (_, applied) = await InitializeAsync(ThroughTheApi(Minimal()));

        applied.Settings.ShouldBe(bare.Settings);
        bare.Settings.Port.ShouldBe(8883);
        bare.Settings.Tls.ShouldBe(new MqttTlsSettings { Enabled = true });
        bare.Settings.CleanSession.ShouldBeFalse();
        bare.Settings.KeepAlive.ShouldBe(TimeSpan.FromSeconds(30));

        // The defaults of the nested fields, which the runtime does not apply: the form shows them.
        var schema = Schema().RawElement.GetProperty("properties");
        schema.GetProperty("tls").GetProperty("properties").GetProperty("enabled").GetProperty("default").GetBoolean().ShouldBeTrue();
        schema.GetProperty("tls").GetProperty("properties").GetProperty("mode").GetProperty("default").GetString().ShouldBe("system");
        schema.GetProperty("auth").GetProperty("properties").GetProperty("clientCertificate").GetProperty("default").GetBoolean().ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, null, true, 8883)]
    [InlineData(true, null, true, 8883)] // allowPlain permits plain TCP, it does not choose it: the form shows TLS ticked.
    [InlineData(true, "{}", true, 8883)]
    [InlineData(true, """{ "enabled": false }""", false, 1883)]
    public async Task MQTT_U_029_TLS_is_on_unless_switched_off(bool allowPlain, string? tls, bool expectedTls, int expectedPort)
    {
        var settings = Minimal(("allowPlain", allowPlain));
        if (tls is not null)
        {
            settings["tls"] = JsonNode.Parse(tls);
        }

        var (result, connector) = await InitializeAsync(ThroughTheApi(settings));

        result.IsSuccess.ShouldBeTrue();
        connector.Settings.Tls.Enabled.ShouldBe(expectedTls);
        connector.Settings.Port.ShouldBe(expectedPort);
    }

    [Theory]
    [InlineData("tls", """{ "enabled": false }""", "/allowPlain")]
    [InlineData("tls", """{ "enabled": "no" }""", "/tls/enabled")]
    [InlineData("tls", """{ "mode": "none" }""", "/tls/mode")]
    [InlineData("tls", """{ "mode": "customCa" }""", "/tls/customCaCertificate")]
    [InlineData("tls", """{ "mode": "customCa", "customCaCertificate": "not a certificate" }""", "/tls/customCaCertificate")]
    [InlineData("tls", """{ "mode": "pin", "pinnedCertificateThumbprint": "ab12" }""", "/tls/pinnedCertificateThumbprint")]
    [InlineData("tls", """{ "ignoreErrors": true }""", "/tls/ignoreErrors")]
    [InlineData("auth", """{ "password": "in the settings" }""", "/auth/password")]
    [InlineData("availability", """{ "topic": "gateway/status" }""", "/availability/onlinePayload")]
    [InlineData("keepAlive", "\"30\"", "/keepAlive")]
    [InlineData("maxDevices", "50001", "/maxDevices")]
    public async Task MQTT_U_030_A_wrong_setting_is_refused_with_its_path(string field, string value, string path)
    {
        var (result, _) = await InitializeAsync(JsonSerializer.SerializeToElement(Minimal((field, JsonNode.Parse(value)))));

        result.IsSuccess.ShouldBeFalse();
        result.Error.FieldErrors.Select(e => e.Path).ShouldContain(path);
        result.Error.ToString()!.ShouldNotContain("in the settings");
    }

    [Fact]
    public async Task MQTT_U_031_The_rate_limit_loses_no_event()
    {
        var settings = Minimal(("allowPlain", true), ("maxMessagesPerSecond", 2));
        settings["tls"] = new JsonObject { ["enabled"] = false };
        settings["mappings"] = new JsonArray(
            new JsonObject { ["id"] = "r_state", ["topic"] = "site/{id}/alert", ["property"] = "measurement.value" },
            new JsonObject { ["id"] = "r_event", ["topic"] = "site/{id}/alert", ["event"] = "alarm" });
        var context = new TestConnectorContext(ThroughTheApi(settings), TestTime.CreateProvider());
        var connector = new MqttConnector();
        (await connector.InitializeAsync(context, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();

        // Far beyond the limit and beyond three times the limit.
        for (var i = 0; i < 20; i++)
        {
            var message = new MqttApplicationMessageBuilder().WithTopic("site/d1/alert")
                .WithPayload("{\"n\":" + i.ToString(CultureInfo.InvariantCulture) + "}").Build();
            await connector.ProcessApplicationMessageAsync(new MqttApplicationMessageReceivedEventArgs("c1", message,
                new MQTTnet.Packets.MqttPublishPacket(), (_, _) => Task.CompletedTask));
        }

        context.Sink.Events.Count.ShouldBe(20);
        context.Sink.Properties.Count.ShouldBe(2);
        context.Health.Status.ShouldBe(ConnectionStatus.Degraded);
    }
}
