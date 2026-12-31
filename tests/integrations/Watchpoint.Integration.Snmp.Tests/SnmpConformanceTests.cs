using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Integration.Snmp.Tests.Support;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Integration.Testing;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

/// <summary>
/// The SNMP vendor: a <see cref="TestAgent"/> (SNMPv3 authPriv, user <c>ops</c>) with a two-port switch. Stopping it makes it silent, as a
/// powered-off agent is for UDP; a refused SET answers <c>notWritable</c>; a slow SET is never answered.
/// </summary>
internal sealed class SnmpAgentSimulator : IVendorSimulator
{
    public const string AuthKey = "conformance-auth-0451";
    public const string PrivKey = "conformance-priv-0451";
    public const string OperStatus = "1.3.6.1.2.1.2.2.1.8.";
    public const string AdminStatus = "1.3.6.1.2.1.2.2.1.7.";

    private int _requestOffset;

    public SnmpAgentSimulator()
    {
        Second.AddUser("ops", AgentSessions.Privacy(AuthProtocol.Sha256, AuthKey, PrivProtocol.Aes128, PrivKey));
        SnmpPollingTests.Switch(Second, (1, 6));
        Agent.AddUser("ops", AgentSessions.Privacy(AuthProtocol.Sha256, AuthKey, PrivProtocol.Aes128, PrivKey));
        SnmpPollingTests.Switch(Agent, (1, 6), (2, 6));
        Agent.Set("1.3.6.1.2.1.31.1.1.1.18.2", SnmpValue.String("Hall <&> \"quoted\" é ü 中 المدخل"));
        Agent.Writable.Add(AdminStatus + "1");
        Agent.Writable.Add(AdminStatus + "2");
    }

    public TestAgent Agent { get; } = new();

    /// <summary>Another agent, asked only where the settings name it.</summary>
    public TestAgent Second { get; } = new();

    public ValueTask StartAsync(CancellationToken ct = default)
    {
        Agent.Silent = false;
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken ct = default)
    {
        Agent.Silent = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask DropConnectionAsync(CancellationToken ct = default) => StopAsync(ct);

    public ValueTask RestoreConnectionAsync(CancellationToken ct = default) => StartAsync(ct);

    public ValueTask InjectStateChangeAsync(string nativeId, string propertyPath, object? value, CancellationToken ct = default)
    {
        if (nativeId.StartsWith("if", StringComparison.Ordinal) && propertyPath == "net.interface.operStatus")
        {
            Agent.Set(OperStatus + nativeId[2..], SnmpValue.Int(Equals(value, "down") ? 2 : 1));
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask InjectEventAsync(string nativeId, string eventPath, IReadOnlyDictionary<string, object?>? payload = null, CancellationToken ct = default) =>
        ValueTask.CompletedTask;

    public void FailNextCommand(string? failureCategory = null, string? messageKey = null, IReadOnlyDictionary<string, object?>? messageArgs = null)
    {
        Agent.OnSet = (_, _) =>
        {
            Agent.OnSet = null;
            return SnmpErrorStatus.NotWritable;
        };
    }

    public void DelayNextCommand(TimeSpan delay) => Agent.DropNextSet = true;

    public ValueTask RenameDeviceAsync(string nativeId, string newDisplayName, CancellationToken ct = default)
    {
        if (nativeId.StartsWith("if", StringComparison.Ordinal))
        {
            Agent.Set("1.3.6.1.2.1.31.1.1.1.18." + nativeId[2..], SnmpValue.String(newDisplayName));
        }

        return ValueTask.CompletedTask;
    }

    public long GetRequestCount() => Agent.Requests - Volatile.Read(ref _requestOffset);

    public void ResetRequestCount() => Volatile.Write(ref _requestOffset, Agent.Requests);

    public async ValueTask DisposeAsync()
    {
        await Agent.DisposeAsync();
        await Second.DisposeAsync();
    }
}

public sealed class SnmpConformanceTests : ConnectorConformanceTests<SnmpConnector>
{
    protected override (string Device, string Property, object NewValue)? RefreshedChange => ("if1", "net.interface.operStatus", "down");

    private static readonly string[] _profiles = ["generic-mib2", "if-mib-ports"];

    private static ConnectorCommand Disable(string port, DateTimeOffset deadline) =>
        new(Guid.NewGuid(), new DeviceHandle(new DeviceKey("sw1", port), "net.switch-port", "1.0.0", new Dictionary<string, WpValue>(), []),
            "net.interface.disable", new Dictionary<string, WpValue>(), deadline, 1, CommandPriority.Normal);

    /// <summary>
    /// The connector's own time is the test's clock, but its requests go over real UDP and wait on the real clock: a lost datagram is sent
    /// again, instead of waiting for a clock the test does not advance.
    /// </summary>
    protected override SnmpConnector CreateConnector() => new(_ => new UdpSnmpClient(TimeProvider.System));

    /// <summary>Runs <paramref name="work"/> while advancing the connector's clock, so the command deadline elapses.</summary>
    private static async Task<T> AdvancingAsync<T>(Microsoft.Extensions.Time.Testing.FakeTimeProvider time, Func<Task<T>> work)
    {
        var task = work();
        for (var i = 0; i < 500 && !task.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        }

        return await task;
    }

    protected override IVendorSimulator CreateSimulator() => new SnmpAgentSimulator();

    protected override JsonElement CreateSettings(IVendorSimulator sim) => Settings(("sw1", ((SnmpAgentSimulator)sim).Agent));

    /// <summary>Of the second switch only a port was imported and is switched off; of the first the switch itself is on.</summary>
    protected override PolledDevices Polling(IVendorSimulator sim)
    {
        var agents = (SnmpAgentSimulator)sim;
        return new PolledDevices(Device("sw2", "if1"), Device("sw1", ProfileLoader.AgentDeviceId), TimeSpan.FromSeconds(10),
            d => d.Key.ServerNativeId == "sw1" ? agents.Agent.Polls : agents.Second.Requests, Settings(("sw1", agents.Agent), ("sw2", agents.Second)));

        static DeviceHandle Device(string agent, string id) => new(new DeviceKey(agent, id), "net.switch-port", "1.0.0", new Dictionary<string, WpValue>(), []);
    }

    private static JsonElement Settings(params (string Id, TestAgent Agent)[] agents) => JsonSerializer.SerializeToElement(new
    {
        agents = agents.Select(a => new
        {
            id = a.Id,
            name = "Switch <&> \"quoted\" é 中",
            address = "127.0.0.1",
            port = a.Agent.Port,
            version = "v3",
            credentials = "ops",
            profiles = _profiles,
            interval = "PT10S",
            timeout = "PT1S",
        }),
        credentialSets = new object[] { new { id = "ops", version = "v3", user = "ops", authProtocol = "sha256", privProtocol = "aes128" } },
    });

    protected override JsonElement CreateInvalidSettings(IVendorSimulator sim) =>
        JsonSerializer.SerializeToElement(new { agents = new[] { new { id = "sw1", address = "127.0.0.1", credentials = "missing" } } });

    protected override IReadOnlyDictionary<string, string> CreateSecrets(IVendorSimulator sim) =>
        new Dictionary<string, string> { ["authKey:ops"] = SnmpAgentSimulator.AuthKey, ["privKey:ops"] = SnmpAgentSimulator.PrivKey };

    protected override IReadOnlyDictionary<string, string> CreateWrongSecrets(IVendorSimulator sim) =>
        new Dictionary<string, string> { ["authKey:ops"] = "wrong-auth-key-9999", ["privKey:ops"] = SnmpAgentSimulator.PrivKey };

    protected override ConformanceOptions Options => new()
    {
        SupportsCredentials = true,
        SupportsTls = false,
        SupportsEventCatchUp = false,
        SupportsCommands = true,
        SupportsBatchCommands = false,
        SupportsPaging = false,
        DeclaredLatency = TimeSpan.FromSeconds(10),
        TestTimeout = TimeSpan.FromSeconds(10),
        StartTimeout = TimeSpan.FromSeconds(5),
        StopTimeout = TimeSpan.FromSeconds(5),
    };

    /// <summary>UDP has no refusal: a silent agent is unreachable once its timeout and retries elapse.</summary>
    public override async Task INT_C_003_TestAsync_unreachable_when_simulator_stopped()
    {
        await using var sim = CreateSimulator();
        await sim.StopAsync();
        var time = TestTime.CreateProvider();
        await using var connector = CreateConnector();
        using var context = new TestConnectorContext(CreateSettings(sim), time, CreateSecrets(sim));
        await connector.InitializeAsync(context, CancellationToken.None);

        var result = await connector.TestAsync(CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.Failure.ShouldBe(FailureCategory.Unreachable);
    }

    public override async Task INT_C_015_Declared_commands_succeed_and_register_at_simulator()
    {
        await using var sim = (SnmpAgentSimulator)CreateSimulator();
        var time = TestTime.CreateProvider();
        await using var connector = CreateConnector();
        using var context = new TestConnectorContext(CreateSettings(sim), time, CreateSecrets(sim));
        await connector.InitializeAsync(context, CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);
        await connector.RefreshAsync(RefreshScope.All, CancellationToken.None);
        sim.ResetRequestCount();

        var result = await connector.ExecuteAsync(Disable("if1", time.GetUtcNow().AddSeconds(5)), CancellationToken.None);

        result.Outcome.ShouldBe(CommandOutcome.Succeeded);
        sim.Agent.Get(SnmpAgentSimulator.AdminStatus + "1")!.Number.ShouldBe(2);
        sim.GetRequestCount().ShouldBeGreaterThan(0);
        await connector.StopAsync(CancellationToken.None);
    }

    public override async Task INT_C_016_Refused_command_returns_failed_with_bundle_key()
    {
        await using var sim = CreateSimulator();
        sim.FailNextCommand("RefusedBySystem", "errors.refused");
        var time = TestTime.CreateProvider();
        await using var connector = CreateConnector();
        using var context = new TestConnectorContext(CreateSettings(sim), time, CreateSecrets(sim));
        await connector.InitializeAsync(context, CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);
        await connector.RefreshAsync(RefreshScope.All, CancellationToken.None);

        var result = await connector.ExecuteAsync(Disable("if1", time.GetUtcNow().AddSeconds(5)), CancellationToken.None);

        result.Outcome.ShouldBe(CommandOutcome.Failed);
        result.Failure.ShouldBe(FailureCategory.RefusedBySystem);
        SnmpMessages.All.ShouldContain(result.Message!.Key);
        await connector.StopAsync(CancellationToken.None);
    }

    public override async Task INT_C_017_Slow_command_beyond_deadline_fails_timeout_without_exception()
    {
        await using var sim = CreateSimulator();
        var time = TestTime.CreateProvider();
        await using var connector = CreateConnector();
        using var context = new TestConnectorContext(CreateSettings(sim), time, CreateSecrets(sim));
        await connector.InitializeAsync(context, CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);
        await connector.RefreshAsync(RefreshScope.All, CancellationToken.None);
        sim.DelayNextCommand(TimeSpan.FromSeconds(10));

        var result = await AdvancingAsync(time, () => connector.ExecuteAsync(Disable("if1", time.GetUtcNow().AddMilliseconds(800)), CancellationToken.None).AsTask());

        result.Outcome.ShouldBe(CommandOutcome.Failed);
        result.Failure.ShouldBe(FailureCategory.Timeout);
        result.Message!.Key.ShouldBe(SnmpMessages.CommandTimeout);
        await connector.StopAsync(CancellationToken.None);
    }

    /// <summary>Port devices come from the agent's tables, so they exist once polled; ifAlias is the vendor-side name.</summary>
    public override async Task INT_C_011_Renaming_device_keeps_native_id_unchanged()
    {
        await using var sim = CreateSimulator();
        var time = TestTime.CreateProvider();
        await using var connector = CreateConnector();
        using var context = new TestConnectorContext(CreateSettings(sim), time, CreateSecrets(sim));
        await connector.InitializeAsync(context, CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);
        await connector.RefreshAsync(RefreshScope.All, CancellationToken.None);

        await sim.RenameDeviceAsync("if2", "Renamed <port>");
        await connector.RefreshAsync(RefreshScope.All, CancellationToken.None);
        var after = await connector.DescribeAsync(CancellationToken.None);

        var port = after.Devices.Single(d => d.NativeId == "if2");
        port.VendorAttributes["alias"].ShouldBe(WpValue.String("Renamed <port>"));
        await connector.StopAsync(CancellationToken.None);
    }

    /// <summary>Vendor strings (agent name, ifAlias with markup and Unicode) round-trip unchanged.</summary>
    public override async Task INT_C_034_Vendor_input_special_characters_round_trip_safely()
    {
        await using var sim = CreateSimulator();
        var time = TestTime.CreateProvider();
        await using var connector = CreateConnector();
        using var context = new TestConnectorContext(CreateSettings(sim), time, CreateSecrets(sim));
        await connector.InitializeAsync(context, CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);
        await connector.RefreshAsync(RefreshScope.All, CancellationToken.None);

        var inventory = await connector.DescribeAsync(CancellationToken.None);

        inventory.Validate().IsSuccess.ShouldBeTrue();
        inventory.Devices.Single(d => d.NativeId == "if2").VendorAttributes["alias"].ShouldBe(WpValue.String("Hall <&> \"quoted\" é ü 中 المدخل"));
        inventory.Servers.Single().VendorName.ShouldBe("Switch <&> \"quoted\" é 中");
        await connector.StopAsync(CancellationToken.None);
    }
}
