using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Server;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Mqtt;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

public sealed partial class ConnectionApiTests
{
    [Fact]
    public async Task MQTT_U_020_Publish_through_the_API_needs_the_right_and_a_confirmation_and_is_audited()
    {
        var published = new ConcurrentQueue<MqttApplicationMessage>();
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var broker = new MqttFactory().CreateMqttServer(new MqttServerOptionsBuilder().WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.None)
            .WithDefaultEndpointPort(port).Build());
        broker.InterceptingPublishAsync += e =>
        {
            published.Enqueue(e.ApplicationMessage);
            return Task.CompletedTask;
        };
        await broker.StartAsync();

        await using var h = new ConnectionHarness();
        h.Host.OtherFactory = () => new MqttConnector();
        h.Packages.Actions = await MqttActionsAsync();
        h.Packages.SettingsSchema = new(ConnectionHarness.ServerType, ConnectionHarness.Json(await MqttFileAsync("settings", "mqtt.settings.json")),
            [new SecretFieldSchema("password", "password", false)], null);
        await using var api = await ApiAsync(h);
        using var admin = api.Client(admin: true);
        using var user = api.Client(admin: false);
        var settings = $$"""
            { "host": "127.0.0.1", "port": {{port}}, "allowPlain": true, "tls": { "enabled": false },
              "mappings": [ { "id": "r1", "topic": "sensors/{id}/temp", "property": "measurement.value" } ] }
            """;
        var created = await h.Manager.CreateAsync(h.NewConnection(settings: settings), ConnectionHarness.Ctx, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? null : created.Error.Code.Value + " " + string.Join(',', created.Error.FieldErrors.Select(f => f.Path + " " + f.Code.Value)));
        var id = created.Value;
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var path = $"/api/v1/connections/{id.Value:D}/diagnostics/publish";
        var args = new { topic = "relays/r1/set", payload = "on" };

        (await CodeAsync(await RunAsync(user, path, new { args, confirm = true }))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await CodeAsync(await RunAsync(admin, path, new { args }))).ShouldBe((HttpStatusCode.UnprocessableEntity, IntegrationErrors.ConfirmationRequired));
        published.ShouldBeEmpty();
        h.Audit.Records.ShouldBeEmpty("nothing reached the connector");

        using var ran = await RunAsync(admin, path, new { args, confirm = true });
        ran.StatusCode.ShouldBe(HttpStatusCode.OK);
        var answer = await ran.Content.ReadAsStringAsync(Ct);
        answer.ShouldNotContain("S3cret-value!");
        await Eventually.UntilAsync(() => published.Count == 1, because: "the broker received it", ct: Ct);
        (published.Single().Topic, Encoding.UTF8.GetString(published.Single().PayloadSegment)).ShouldBe(("relays/r1/set", "on"));

        var record = h.Audit.Records.Single();
        (record.Action.Value, record.Outcome, record.Details!.Value.GetProperty("action").GetString(), record.Details!.Value.GetProperty("writesToDevice").GetBoolean())
            .ShouldBe(("integrations.diagnosticActionRun", AuditOutcome.Success, "publish", true));
        record.Details!.Value.GetProperty("args").GetProperty("topic").GetString().ShouldBe("relays/r1/set");
        record.Details!.Value.GetRawText().ShouldNotContain("S3cret-value!");
        await broker.StopAsync();
    }

    private static Task<string> MqttFileAsync(params string[] parts)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "global.json")))
        {
            root = root.Parent!;
        }

        return File.ReadAllTextAsync(Path.Combine([root.FullName, "src", "integrations", "Watchpoint.Integration.Mqtt", .. parts]), Ct);
    }

    /// <summary>The actions as the connector's manifest declares them.</summary>
    private static async Task<List<ConnectorDiagnosticAction>> MqttActionsAsync()
    {
        using var manifest = JsonDocument.Parse(await MqttFileAsync("manifest.json"));
        return [.. manifest.RootElement.GetProperty("connectors")[0].GetProperty("diagnosticActions").EnumerateArray().Select(a =>
            new ConnectorDiagnosticAction(a.GetProperty("id").GetString()!,
                a.TryGetProperty("parameters", out var parameters) ? parameters.Clone() : null,
                a.TryGetProperty("writesToDevice", out var writes) && writes.GetBoolean()))];
    }
}
