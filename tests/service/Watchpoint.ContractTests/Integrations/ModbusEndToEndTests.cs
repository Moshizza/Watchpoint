using System.Net.Http.Json;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.ContractTests.Commands;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>C-MODBUS's own spec test (§11) that needs the real integration runtime, commands and state (T1.17b, moved
/// from T4.05 — "MODB-I-002 in T1.17b"): commands with verification end-to-end (CMD + STA).</summary>
[Trait("spec", "C-MODBUS")]
public sealed class ModbusEndToEndTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MODB_I_002_Commands_with_verification_end_to_end()
    {
        await using var server = new RelayModbusServer();
        await using var node = await ContractNode.StartAsync(postgres, nameof(MODB_I_002_Commands_with_verification_end_to_end), Ct,
            new ContractNodeOptions
            {
                Stage = (builtinPath, key) => ModbusPackage.Stage(Modbus.ContentSource, AppContext.BaseDirectory, Path.Combine(builtinPath, "modbus"), key),
            });
        using var admin = await node.AdminAsync(Ct);

        var connection = await Modbus.ConnectAsync(node, server);
        var relay = Modbus.DeviceId(node, connection);
        var states = node.Get<IStateReader>();

        // Baseline: the relay's coil starts off, and STA agrees once the connector has polled it.
        await Eventually.UntilAsync(() => On(states, relay) == WpValue.Bool(false), TestTimeouts.Container, "the relay starts off in STA", ct: Ct);

        // End to end: API -> CMD -> IRT -> the connector writes the coil on the real socket -> the connector's own
        // write+read-back verify succeeds -> CMD's own expectedEffect (switchable.on = true) is confirmed from STA.
        var verified = await CommandSteps.UntilAsync(node, await CommandSteps.RequestAsync(admin, relay, "switchable.switchOn"), CommandSteps.IsFinal,
            "the switchOn command finished");
        verified.State.ShouldBe(CommandState.Verified,
            verified.Failure is { } f ? $"{f.Category} {f.MessageKey} {string.Join(",", f.Args.Select(a => $"{a.Key}={a.Value}"))}" : node.Problems());
        server.Coil(0).ShouldBeTrue("the real Modbus server's coil 0 (do-1) was actually written");
        On(states, relay).ShouldBe(WpValue.Bool(true));

        var off = await CommandSteps.UntilAsync(node, await CommandSteps.RequestAsync(admin, relay, "switchable.switchOff"), CommandSteps.IsFinal,
            "the switchOff command finished");
        off.State.ShouldBe(CommandState.Verified, off.Failure is { } f2 ? $"{f2.Category} {f2.MessageKey}" : node.Problems());
        server.Coil(0).ShouldBeFalse();
        On(states, relay).ShouldBe(WpValue.Bool(false));
    }

    [Fact]
    public async Task MODB_I_007_Protocol_trace_download_shows_the_exchanges_of_a_running_connection()
    {
        await using var server = new RelayModbusServer();
        await using var node = await ContractNode.StartAsync(postgres, nameof(MODB_I_007_Protocol_trace_download_shows_the_exchanges_of_a_running_connection), Ct,
            new ContractNodeOptions
            {
                Stage = (builtinPath, key) => ModbusPackage.Stage(Modbus.ContentSource, AppContext.BaseDirectory, Path.Combine(builtinPath, "modbus"), key),
            });
        using var admin = await node.AdminAsync(Ct);
        var connection = await Modbus.ConnectAsync(node, server);
        var url = $"api/v1/connections/{connection.Value:D}/protocol-trace";
        (await admin.GetStringAsync(url, Ct)).ShouldNotContain("PROTOCOL ", Case.Sensitive);

        // Started while the connection polls: its next polls are in the file, request and response, without a restart.
        (await admin.PostAsJsonAsync(url, new { duration = "PT5M" }, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TestTimeouts.Container);
        string text;
        while (!(text = await admin.GetStringAsync(url, timeout.Token)).Contains("PROTOCOL RECEIVED: unit 1 function ", StringComparison.Ordinal))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, timeout.Token);
        }

        text.ShouldContain("Trace ProtocolTrace: PROTOCOL SENT: unit 1 function ");
        node.Get<IConnectionManager>().GetStatus(connection).RestartCount.ShouldBe(0);
    }

    private static WpValue? On(IStateReader states, DeviceId relay) =>
        states.Get(relay.Value) is { IsSuccess: true } s && s.Value.Properties.TryGetValue(PropertyPath.FromTrusted("switchable.on"), out var p) ? p.Value : null;
}
