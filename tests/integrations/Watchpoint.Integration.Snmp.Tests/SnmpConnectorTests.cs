using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Snmp.Commands;
using Watchpoint.Integration.Snmp.Polling;
using Watchpoint.Integration.Snmp.Tests.Support;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

public sealed class SnmpConnectorTests
{
    private const string AdminStatus = "1.3.6.1.2.1.2.2.1.7";

    private static readonly string[] _portColumns =
    [
        "1.3.6.1.2.1.2.2.1.1", "1.3.6.1.2.1.2.2.1.2", "1.3.6.1.2.1.2.2.1.3", "1.3.6.1.2.1.2.2.1.6", AdminStatus, "1.3.6.1.2.1.2.2.1.8",
        "1.3.6.1.2.1.2.2.1.14", "1.3.6.1.2.1.2.2.1.20", "1.3.6.1.2.1.31.1.1.1.1", "1.3.6.1.2.1.31.1.1.1.6", "1.3.6.1.2.1.31.1.1.1.10",
        "1.3.6.1.2.1.31.1.1.1.15", "1.3.6.1.2.1.31.1.1.1.18",
    ];

    private static object Settings(params object[] agents) => new { agents };

    private static void RemovePort(TestAgent agent, int index)
    {
        foreach (var column in _portColumns)
        {
            agent.Remove(column + "." + index);
        }
    }

    private static ConnectorCommand Command(string device, string command) =>
        new(Guid.NewGuid(), new DeviceHandle(new DeviceKey("sw1", device), "net.switch-port", "1.0.0", new Dictionary<string, WpValue>(), []), command,
            new Dictionary<string, WpValue>(), DateTimeOffset.MaxValue, 1, CommandPriority.Normal);

    [Fact]
    public async Task SNMP_U_007_One_polling_job_per_interval_with_spread_offsets()
    {
        await using var a = new TestAgent();
        await using var b = new TestAgent();
        await using var h = await SnmpHarness.CreateAsync(Settings(SnmpHarness.Agent(a, "a"), SnmpHarness.Agent(b, "b")));
        await h.StartAsync();

        h.Context.Scheduler.Jobs.ShouldHaveSingleItem().Interval.ShouldBe(TimeSpan.FromMinutes(1));
        SnmpConnector.Offset(1, 2, TimeSpan.FromMinutes(1)).ShouldBe(TimeSpan.FromSeconds(30));
        h.Logs.WithEventId(5400).ShouldHaveSingleItem().RenderedMessage.ShouldContain("2 agents");
    }

    [Fact]
    public async Task SNMP_U_032_An_agent_is_asked_as_long_as_one_of_its_devices_is_on()
    {
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6), (2, 6));
        await using var h = await SnmpHarness.CreateAsync(Settings(SnmpHarness.Agent(agent)));
        h.Context.Devices.Add(Port("if1"));
        h.Context.Devices.Disable(Port("if2").Key);
        await h.StartAsync();
        await h.PollAsync();
        agent.Requests.ShouldBeGreaterThan(0);

        h.Context.Devices.Disable(Port("if1").Key);
        await h.PollAsync(); // waits for a poll that runs
        var asked = agent.Requests;
        await h.PollAsync();
        agent.Requests.ShouldBe(asked);
        h.Context.Sink.ServerHealths[^1].Connectivity.ShouldBe(Connectivity.Unknown, "nobody knows whether it is there");
        h.Context.Sink.ServerHealths.ShouldNotContain(s => s.Connectivity == Connectivity.Offline);
        h.Context.Sink.DeviceHealths.ShouldNotContain(d => d.Connectivity == Connectivity.Offline);

        var reports = h.Context.Sink.DeviceHealths.Count;
        h.Context.Devices.Add(Port("if1"));
        await SnmpHarness.Eventually(() => h.Context.Sink.DeviceHealths.Skip(reports).Any(d => d.Device.NativeId == "if1" && d.Connectivity == Connectivity.Online));
        h.Context.Sink.ServerHealths[^1].Connectivity.ShouldBe(Connectivity.Online);

        static DeviceHandle Port(string id) => new(new DeviceKey("sw1", id), "net.switch-port", "1.0.0", new Dictionary<string, WpValue>(), []);
    }

    [Fact]
    public async Task SNMP_U_008_Rows_become_devices_removals_are_debounced_and_the_inventory_is_persisted()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6), (2, 6), (3, 24));
        var settings = Settings(SnmpHarness.Agent(agent));
        await using var h = await SnmpHarness.CreateAsync(settings);

        var before = h.Connector.Describe();
        before.Servers.ShouldHaveSingleItem().NativeId.ShouldBe("sw1");
        before.Devices.ShouldHaveSingleItem().NativeId.ShouldBe("agent", "each agent has its implicit device before the first poll");

        await h.StartAsync();
        await h.PollAsync();
        await h.FlushInventoryAsync(1);

        var inventory = h.Context.Sink.InventoryChanges[^1];
        inventory.IsComplete.ShouldBeTrue();
        inventory.Devices.Select(d => d.NativeId).ShouldBe(["agent", "if1", "if2"], "port 3 (type 24, loopback) is excluded by the include filter");
        var port = inventory.Devices[1];
        port.TypeId.ShouldBe("net.switch-port");
        port.VendorName.ShouldBe("Port 1");
        port.VendorAttributes["ifIndex"].ShouldBe(WpValue.Int(1));
        port.VendorAttributes["ifName"].ShouldBe(WpValue.String("Gi0/1"));
        inventory.Servers[0].VendorAttributes["sysName"].ShouldBe(WpValue.String("sw-1"));
        h.Values("if1", "net.interface.operStatus").ShouldContain(WpValue.Enum("up"));
        h.Values("agent", "snmp.upTime").ShouldNotBeEmpty();
        h.Context.Sink.DeviceHealths.ShouldContain(d => d.Device.NativeId == "if2" && d.Connectivity == Connectivity.Online);

        RemovePort(agent, 2);
        await h.PollAsync();
        h.Context.FakeTime.Advance(SnmpConnector.InventoryDebounce);
        await h.PollAsync();
        h.Context.Sink.InventoryChanges.Count.ShouldBe(1, "a row missing from one poll is kept");
        await h.PollAsync();
        await h.FlushInventoryAsync(2);
        h.Context.Sink.InventoryChanges[^1].Devices.Select(d => d.NativeId).ShouldBe(["agent", "if1"]);

        var key = AgentRuntime.StoreKey("sw1");
        var stored = (await h.Context.Store.GetAsync(key, ct)).ShouldNotBeNull();
        var hash = (await h.Context.Store.GetAsync(SnmpConnector.InventoryHashKey, ct)).ShouldNotBeNull();
        await using var restarted = await SnmpHarness.CreateAsync(settings, stored: new Dictionary<string, byte[]>
        {
            [key] = stored,
            [SnmpConnector.InventoryHashKey] = hash,
        });
        restarted.Connector.Describe().Devices.Select(d => d.NativeId).ShouldBe(["agent", "if1"], "the inventory is known before the first poll");
        await restarted.StartAsync();
        restarted.Context.Sink.InventoryChanges.ShouldBeEmpty("an unchanged inventory is not reported again");
    }

    [Fact]
    public async Task SNMP_U_010_Timeouts_make_the_agent_offline_and_its_devices_unknown_until_it_answers_again()
    {
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6));
        await using var h = await SnmpHarness.CreateAsync(Settings(SnmpHarness.Agent(agent)));
        await h.StartAsync();
        await h.PollAsync();
        h.Context.Sink.ServerHealths[^1].Connectivity.ShouldBe(Connectivity.Online);

        h.Client.Fail = SnmpFailure.Timeout;
        await h.PollAsync();
        await h.PollAsync();

        var server = h.Context.Sink.ServerHealths[^1];
        server.Connectivity.ShouldBe(Connectivity.Offline);
        server.Reason.ShouldBe(SnmpConnector.UnreachableReason);
        var port = h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "if1");
        port.Connectivity.ShouldBe(Connectivity.Unknown);
        port.Reason.ShouldBe(SnmpConnector.UnreachableReason);
        h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "agent").Connectivity.ShouldBe(Connectivity.Unknown);
        h.Logs.WithEventId(5401).ShouldHaveSingleItem("logged on the transition only");
        h.Context.Metrics.Gauges["agents_offline"].ShouldBe(1);

        h.Client.Fail = null;
        await h.PollAsync();
        h.Context.Sink.ServerHealths[^1].Connectivity.ShouldBe(Connectivity.Online);
        h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "if1").Connectivity.ShouldBe(Connectivity.Online);
        h.Logs.WithEventId(5403).ShouldHaveSingleItem();
        h.Connector.Describe().Devices.Count.ShouldBe(2, "an unreachable agent keeps its devices");
    }

    [Fact]
    public async Task SNMP_U_012_Authentication_reports_raise_the_configError_fault_with_a_plain_message()
    {
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6));
        await using var h = await SnmpHarness.CreateAsync(Settings(SnmpHarness.Agent(agent)));
        await h.StartAsync();
        await h.PollAsync();

        h.Client.Fail = SnmpFailure.Authentication;
        await h.PollAsync();

        var server = h.Context.Sink.ServerHealths[^1];
        server.Connectivity.ShouldBe(Connectivity.Degraded);
        server.Faults.ShouldBe([SnmpConnector.ConfigErrorFault]);
        server.Reason.ShouldBe("usmStatsWrongDigests");
        h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "if1").Reason.ShouldBe(SnmpConnector.ConfigErrorFault);
        h.Logs.WithEventId(5402).ShouldHaveSingleItem().RenderedMessage.ShouldContain("usmStatsWrongDigests");
    }

    [Fact]
    public async Task SNMP_U_013_Credential_sets_read_their_secrets_and_a_missing_secret_is_a_configError()
    {
        await using var agent = new TestAgent { ReadCommunity = "unused" };
        SnmpPollingTests.Switch(agent, (1, 6));

        // No secret for the default set: the agent is not polled and its server shows the fault.
        await using (var missing = await SnmpHarness.CreateAsync(Settings(SnmpHarness.Agent(agent)), new Dictionary<string, string>()))
        {
            await missing.StartAsync();
            var server = missing.Context.Sink.ServerHealths.ShouldHaveSingleItem();
            server.Faults.ShouldBe([SnmpConnector.ConfigErrorFault]);
            server.Reason!.ShouldContain("community:default");
            missing.Context.Scheduler.Jobs.ShouldBeEmpty();
            missing.Client.Sent.ShouldBeEmpty();
        }

        // A named v2c set uses community:<id>.
        var rw = new
        {
            agents = new[] { SnmpHarness.Agent(agent, credentials: "rw") },
            credentialSets = new object[] { new { id = "rw", version = "v2c" } },
        };
        await using (var h = await SnmpHarness.CreateAsync(rw, new Dictionary<string, string> { ["community:rw"] = "private" }))
        {
            await h.StartAsync();
            await h.PollAsync();
            h.Context.Sink.ServerHealths[^1].Connectivity.ShouldBe(Connectivity.Online);
        }

        // A v3 set uses authKey:<id> and privKey:<id>.
        agent.AddUser("ops", AgentSessions.Privacy(AuthProtocol.Sha256, "authpass123", PrivProtocol.Aes128, "privpass123"));
        var v3 = new
        {
            agents = new[] { SnmpHarness.Agent(agent, version: "v3", credentials: "ops") },
            credentialSets = new object[] { new { id = "ops", version = "v3", user = "ops", authProtocol = "sha256", privProtocol = "aes128" } },
        };
        await using (var h = await SnmpHarness.CreateAsync(v3, new Dictionary<string, string> { ["authKey:ops"] = "authpass123", ["privKey:ops"] = "privpass123" }))
        {
            await h.StartAsync();
            await h.PollAsync();
            h.Context.Sink.ServerHealths[^1].Connectivity.ShouldBe(Connectivity.Online);
            h.Values("if1", "net.interface.operStatus").ShouldContain(WpValue.Enum("up"));
        }

        // The privacy key missing: configError naming the field.
        await using (var h = await SnmpHarness.CreateAsync(v3, new Dictionary<string, string> { ["authKey:ops"] = "authpass123" }))
        {
            await h.StartAsync();
            h.Context.Sink.ServerHealths.ShouldHaveSingleItem().Reason!.ShouldContain("privKey:ops");
        }
    }

    [Fact]
    public async Task SNMP_U_018_Set_commands_map_error_statuses_and_read_back_the_value()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6));
        agent.Writable.Add(AdminStatus + ".1");
        await using var h = await SnmpHarness.CreateAsync(Settings(SnmpHarness.Agent(agent)), new Dictionary<string, string> { ["community:default"] = "private" });
        await h.StartAsync();
        await h.PollAsync();

        var disable = Command("if1", "net.interface.disable");
        var result = await h.Connector.ExecuteAsync(disable, ct);
        result.Outcome.ShouldBe(CommandOutcome.Succeeded);
        agent.Get(AdminStatus + ".1")!.Number.ShouldBe(2);
        var readBack = h.Context.Sink.Properties.Last(p => p.Device.NativeId == "if1" && p.PropertyPath == "net.interface.adminStatus");
        readBack.Value.ShouldBe(WpValue.Enum("down"));
        readBack.CausedByCommand.ShouldBe(disable.CommandId);

        agent.OnSet = (_, _) => SnmpErrorStatus.WrongValue;
        var wrong = await h.Connector.ExecuteAsync(Command("if1", "net.interface.enable"), ct);
        wrong.Outcome.ShouldBe(CommandOutcome.Failed);
        wrong.Failure.ShouldBe(FailureCategory.InvalidState);
        wrong.VendorCode.ShouldBe("wrongValue");
        wrong.Message!.Key.ShouldBe(SnmpMessages.WrongValue);

        agent.OnSet = null;
        agent.Writable.Clear();
        var denied = await h.Connector.ExecuteAsync(Command("if1", "net.interface.enable"), ct);
        denied.Failure.ShouldBe(FailureCategory.RefusedBySystem);
        denied.VendorCode.ShouldBe("notWritable");
        denied.Message!.Key.ShouldBe(SnmpMessages.NotWritable);

        (await h.Connector.ExecuteAsync(Command("if1", "health.refresh"), ct)).Outcome.ShouldBe(CommandOutcome.NotSupported);
        (await h.Connector.ExecuteAsync(Command("agent", "net.interface.enable"), ct)).Outcome.ShouldBe(CommandOutcome.NotSupported);

        h.Client.Fail = SnmpFailure.Timeout;
        (await h.Connector.ExecuteAsync(Command("if1", "net.interface.enable"), ct)).Failure.ShouldBe(FailureCategory.Unreachable);

        var generic = SetMapper.Map(new SnmpResponse(SnmpErrorStatus.GenErr, 1, []));
        generic.Failure.ShouldBe(FailureCategory.RefusedBySystem);
        generic.Message!.Key.ShouldBe(SnmpMessages.SetFailed);
    }

    [Fact]
    public async Task SNMP_U_025_A_poll_that_read_before_a_command_does_not_replace_the_value_read_back()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6));
        agent.Writable.Add(AdminStatus + ".1");
        await using var h = await SnmpHarness.CreateAsync(Settings(SnmpHarness.Agent(agent)), new Dictionary<string, string> { ["community:default"] = "private" });
        await h.StartAsync();
        await h.PollAsync();

        // A poll has read "up" and is held right before it reports that.
        using var reporting = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var first = 1;
        h.Context.Sink.BeforeProperty = (device, property) =>
        {
            if (device.NativeId == "if1" && property == "net.interface.adminStatus" && Interlocked.Exchange(ref first, 0) == 1)
            {
                reporting.Set();
                goOn.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            }
        };
        var poll = Task.Run(async () => await h.Connector.RefreshAsync(RefreshScope.All, ct), ct);
        reporting.Wait(TimeSpan.FromSeconds(30), ct).ShouldBeTrue();

        var command = Task.Run(async () => await h.Connector.ExecuteAsync(Command("if1", "net.interface.disable"), ct), ct);
        await Task.WhenAny(command, Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, ct));
        goOn.Set();
        await Task.WhenAll(poll, command).WaitAsync(TimeSpan.FromSeconds(30), ct);

        (await command).Outcome.ShouldBe(CommandOutcome.Succeeded);
        h.Context.Sink.Properties.Last(p => p.Device.NativeId == "if1" && p.PropertyPath == "net.interface.adminStatus").Value.ShouldBe(WpValue.Enum("down"));
    }

    [Fact]
    public async Task SNMP_U_024_Stopping_ends_although_a_refresh_polled_before_the_connector_was_connected()
    {
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6));
        await using var h = await SnmpHarness.CreateAsync(Settings(SnmpHarness.Agent(agent)));

        // StartAsync connects in the background, so a refresh right after it may poll first and gather inventory changes.
        await h.Connector.RefreshAsync(RefreshScope.All, CancellationToken.None);
        await h.StartAsync();

        await h.Connector.StopAsync(CancellationToken.None).AsTask().WaitAsync(TestTimeouts.Default, TimeProvider.System, TestContext.Current.CancellationToken);
        h.Context.Sink.InventoryChanges.ShouldNotBeEmpty("stopping reports the gathered changes");
    }

    [Fact]
    public async Task SNMP_U_024_A_refresh_during_a_poll_reads_the_agent_again()
    {
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6));
        await using var h = await SnmpHarness.CreateAsync(Settings(SnmpHarness.Agent(agent)));
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Client.HoldResponses = hold.Task;
        await h.StartAsync();
        await SnmpHarness.Eventually(() => h.Client.Answered == 1);

        agent.Set("1.3.6.1.2.1.1.5.0", SnmpValue.String("renamed"));
        var refreshes = Enumerable.Range(0, 20).Select(_ => h.Connector.RefreshAsync(RefreshScope.All, CancellationToken.None).AsTask()).ToArray();
        hold.SetResult();
        await Task.WhenAll(refreshes).WaitAsync(TestTimeouts.Default, TimeProvider.System, TestContext.Current.CancellationToken);

        h.Connector.Describe().Servers[0].VendorAttributes["sysName"].ShouldBe(WpValue.String("renamed"), "the running poll had read the old name");
        h.Connector.Agents["sw1"].Polls.ShouldBe(2, "all the waiting refreshes share one poll");
    }

    [Fact]
    public void SNMP_U_024_A_poll_completed_since_it_was_asked_for_counts_but_a_cancelled_one_does_not()
    {
        var runtime = new AgentRuntime(SnmpTransportTests.Agent(161, SnmpVersionCode.V2c), 0, [], SnmpPollingTests.Mibs);
        runtime.Enter(runtime.LastStarted, out _).ShouldBe(PollTurn.Started);
        var asked = runtime.LastStarted;
        runtime.Enter(asked, out var first).ShouldBe(PollTurn.Busy);
        runtime.Exit(completed: true);
        first.IsCompleted.ShouldBeTrue();

        runtime.Enter(asked, out _).ShouldBe(PollTurn.Started, "the first poll had started before");
        runtime.Exit(completed: false);
        runtime.Enter(asked, out _).ShouldBe(PollTurn.Started, "the second was cancelled");
        runtime.Exit(completed: true);
        runtime.Enter(asked, out _).ShouldBe(PollTurn.Done, "a slow waiter does not poll once more");
    }

    [Fact]
    public async Task SNMP_U_031_Polls_that_are_skipped_again_and_again_are_warned_of_once()
    {
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent);
        await using var h = await SnmpHarness.CreateAsync(new { agents = new[] { SnmpHarness.Agent(agent) } });
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Client.HoldResponses = hold.Task;
        await h.StartAsync();
        await SnmpHarness.Eventually(() => h.Client.Answered == 1);

        for (var skipped = 1; skipped <= 3; skipped++)
        {
            await h.RoundAsync(TimeSpan.FromHours(1));
            await SnmpHarness.Eventually(() => h.Connector.SkippedPolls == skipped);
        }

        h.Logs.WithEventId(5405).ShouldHaveSingleItem();
        h.Logs.WithEventId(5441).Count().ShouldBe(2);
        hold.SetResult();

        // SNMP-U-033: two scheduled polls in a row on time end it, and that is said once.
        var polled = h.Connector.Agents.Values.ShouldHaveSingleItem();
        await SnmpHarness.Eventually(() => polled.Polls == 1);
        for (var onTime = 1; onTime <= 3; onTime++)
        {
            await h.RoundAsync(TimeSpan.FromHours(1));
            await SnmpHarness.Eventually(() => polled.Polls == 1 + onTime);
            h.Logs.WithEventId(5442).Count().ShouldBe(onTime > 1 ? 1 : 0);
        }
    }

    [Fact]
    public void SNMP_U_031_A_skip_is_news_again_after_two_polls_on_time()
    {
        var runtime = new AgentRuntime(SnmpTransportTests.Agent(161, SnmpVersionCode.V2c), 0, [], SnmpPollingTests.Mibs);
        runtime.OnTime();
        runtime.Skipped().ShouldBeTrue();
        runtime.OnTime();
        runtime.Skipped().ShouldBeFalse("every other poll is skipped: the same trouble");
        runtime.OnTime();
        runtime.OnTime();
        runtime.Skipped().ShouldBeTrue();
    }

    [Fact]
    public async Task SNMP_U_030_An_agent_that_stays_unreachable_leaves_no_silence_a_poll_that_hangs_does()
    {
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent);
        await using var h = await SnmpHarness.CreateAsync(new { agents = new[] { SnmpHarness.Agent(agent) } });
        await h.StartAsync();
        int Connected() => h.Context.Health.History.Count(r => r.Status == ConnectionStatus.Connected);
        async Task PollUntilAsync(Func<bool> condition)
        {
            await Eventually.UntilAsync(async () =>
            {
                await h.Context.Scheduler.TriggerAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
                return condition();
            }, because: "polls", ct: TestContext.Current.CancellationToken);
        }

        h.Client.Fail = SnmpFailure.Timeout;
        var before = Connected();
        await PollUntilAsync(() => Connected() >= before + 5);
        h.Context.Health.History[^1].Status.ShouldBe(ConnectionStatus.Connected);

        // The agent answers, but the answer never gets through.
        h.Client.HoldResponses = new TaskCompletionSource().Task;
        h.Client.Fail = null;
        var sent = h.Client.Answered;
        await PollUntilAsync(() => h.Client.Answered > sent);
        h.Context.FakeTime.Advance(TimeSpan.FromHours(1));
        var hung = Connected();
        for (var minute = 0; minute < 40; minute++)
        {
            await h.Context.Scheduler.TriggerAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        }

        Connected().ShouldBe(hung, "the poll does not end");
    }
}
