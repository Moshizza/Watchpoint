using System.Net;
using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Ping.Checks;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Ping.Tests;

public sealed class PingConnectorTests
{
    private static readonly TimeSpan _round = TimeSpan.FromSeconds(30);

    private static object Targets(params object[] targets) => new { targets };

    private static DeviceHandle Handle(string id) =>
        new(new DeviceKey(PingConnector.ServerNativeId, id), "net.host", "1.0.0", new Dictionary<string, WpValue>(), []);

    private static ConnectorCommand Refresh(string id) =>
        new(Guid.NewGuid(), Handle(id), PingConnector.RefreshCommand, new Dictionary<string, WpValue>(), DateTimeOffset.MaxValue, 1, CommandPriority.Normal);

    [Fact]
    public async Task PING_U_004_One_job_per_interval_and_spread_offsets()
    {
        await using var h = await PingHarness.CreateAsync(Targets(
            new { id = "a", address = "10.0.0.1" },
            new { id = "b", address = "10.0.0.2" },
            new { id = "c", address = "10.0.0.3" },
            new { id = "slow", address = "10.0.0.4", interval = "PT1M" }));
        await h.StartAsync();

        h.Context.Scheduler.Jobs.ShouldBe([("interval-PT30S", _round), ("interval-PT1M", TimeSpan.FromMinutes(1))], ignoreOrder: true);
        PingConnector.Offset(0, 3, _round).ShouldBe(TimeSpan.Zero);
        PingConnector.Offset(1, 3, _round).ShouldBe(TimeSpan.FromSeconds(10));
        PingConnector.Offset(2, 3, _round).ShouldBe(TimeSpan.FromSeconds(20));

        await h.RoundAsync(TimeSpan.Zero);
        await PingHarness.Eventually(() => h.Check.Calls.Count == 2);
        h.Check.Calls.ShouldBe(["a", "slow"], ignoreOrder: true);

        h.Advance(TimeSpan.FromSeconds(10));
        await PingHarness.Eventually(() => h.Check.Calls.Count == 3);
        h.Check.Calls[2].ShouldBe("b");

        h.Advance(TimeSpan.FromSeconds(10));
        await PingHarness.Eventually(() => h.Check.Calls.Count == 4);
        h.Check.Calls[3].ShouldBe("c");
    }

    [Fact]
    public async Task PING_U_005_A_round_overlapping_the_previous_one_is_skipped_and_counted()
    {
        await using var h = await PingHarness.CreateAsync(Targets(new { id = "a", address = "10.0.0.1" }));
        await h.StartAsync();
        h.Check.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await h.RoundAsync(TimeSpan.Zero);
        await PingHarness.Eventually(() => h.Check.Calls.Count == 1);
        await h.RoundAsync(_round);

        await PingHarness.Eventually(() => h.Connector.SkippedRounds == 1);
        h.Check.Calls.Count.ShouldBe(1);
        h.Context.Metrics.Gauges["rounds_skipped"].ShouldBe(1);
        h.Logs.WithEventId(5120).ShouldHaveSingleItem();

        h.Check.Block.SetResult();
        await PingHarness.Eventually(() => h.Values("a", "net.reachability.rtt").Count == 1);
        await h.RoundAsync(_round);
        await PingHarness.Eventually(() => h.Check.Calls.Count == 2);
    }

    [Fact]
    public async Task PING_U_033_Rounds_that_are_skipped_again_and_again_are_warned_of_once()
    {
        await using var h = await PingHarness.CreateAsync(Targets(new { id = "a", address = "10.0.0.1" }));
        await h.StartAsync();

        // Each check takes longer than the interval, so every other round is skipped.
        for (var i = 1; i <= 3; i++)
        {
            await BusyRoundAsync(i);
        }

        h.Logs.WithEventId(5120).ShouldHaveSingleItem();
        h.Logs.WithEventId(5121).Count().ShouldBe(2);

        // Two rounds in a row on time: over. The next skip is news again.
        await QuickRoundAsync(4);
        h.Logs.WithEventId(5122).ShouldBeEmpty("PING-U-035: one round on time is no end yet");
        await QuickRoundAsync(5);
        h.Logs.WithEventId(5122).ShouldHaveSingleItem().Properties["TargetId"].ShouldBe("a");
        await QuickRoundAsync(6);
        h.Logs.WithEventId(5122).ShouldHaveSingleItem("said once");
        await BusyRoundAsync(4);
        h.Logs.WithEventId(5120).Count().ShouldBe(2);

        async Task QuickRoundAsync(int measured)
        {
            await h.RoundAsync(_round);
            await MeasuredAsync(measured);
        }

        async Task BusyRoundAsync(int skipped)
        {
            var block = h.Check.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (calls, measured) = (h.Check.Calls.Count, h.Values("a", "net.reachability.rtt").Count);
            await h.RoundAsync(_round);
            await PingHarness.Eventually(() => h.Check.Calls.Count == calls + 1);
            await h.RoundAsync(_round);
            await PingHarness.Eventually(() => h.Connector.SkippedRounds == skipped);
            h.Check.Block = null;
            block.SetResult();
            await MeasuredAsync(measured + 1);
        }

        // Reported, and the round is over: else the next one could be skipped because of it.
        async Task MeasuredAsync(int count)
        {
            var target = h.Connector.Targets.Single();
            await PingHarness.Eventually(() => h.Values("a", "net.reachability.rtt").Count == count);
            await PingHarness.Eventually(target.TryEnter);
            target.Exit();
        }
    }

    [Fact]
    public async Task PING_U_006_Request_gate_concurrency_is_respected()
    {
        var targets = Enumerable.Range(0, 8).Select(i => (object)new { id = "t" + i, address = "10.0.0." + (i + 1) }).ToArray();
        await using var h = await PingHarness.CreateAsync(Targets(targets), gate: 2);
        await h.StartAsync();
        h.Check.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await h.RoundAsync(TimeSpan.Zero);
        h.Advance(_round);
        await PingHarness.Eventually(() => h.Check.Calls.Count == 2);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, TestContext.Current.CancellationToken);
        h.Check.Calls.Count.ShouldBe(2, "only maxConcurrency checks enter the gate");

        h.Check.Block.SetResult();
        await PingHarness.Eventually(() => h.Check.Calls.Count == 8);
        h.Check.MaxRunning.ShouldBe(2);
        h.Context.Gate.ExecutedPriorities.ShouldAllBe(p => p == CommandPriority.Background);
    }

    [Fact]
    public async Task PING_U_016_Status_events_and_health_only_on_transitions_measures_every_round()
    {
        await using var h = await PingHarness.CreateAsync(new { defaults = new { downAfter = 2, upAfter = 2 }, targets = new object[] { new { id = "a", address = "10.0.0.1" } } });
        await h.StartAsync();
        h.Check.Enqueue("a", ScriptedCheck.Ok(5, 0), ScriptedCheck.Ok(6, 0), ScriptedCheck.Ok(7, 0), ScriptedCheck.Fail(), ScriptedCheck.Fail(),
            ScriptedCheck.Fail(), ScriptedCheck.Ok(5, 0), ScriptedCheck.Ok(5, 0));

        for (var i = 0; i < 8; i++)
        {
            await h.RoundAsync(i == 0 ? TimeSpan.Zero : _round);
            await PingHarness.Eventually(() => h.Values("a", "net.reachability.packetLoss").Count == i + 1);
        }

        h.Values("a", "net.reachability.rtt").Count.ShouldBe(5, "rtt every successful round");
        h.Values("a", "net.reachability.status").ShouldBe([WpValue.Enum("unknown"), WpValue.Enum("up"), WpValue.Enum("down"), WpValue.Enum("up")]);
        h.Events("a").ShouldBe(["net.reachability.wentDown", "net.reachability.cameUp"]);
        h.Context.Sink.DeviceHealths.Where(d => d.Device.NativeId == "a").Select(d => d.Connectivity)
            .ShouldBe([Connectivity.Unknown, Connectivity.Online, Connectivity.Offline, Connectivity.Online]);
        h.Logs.WithEventId(5111).Count().ShouldBe(3);
        h.Context.Metrics.Gauges["targets_down"].ShouldBe(0);
        h.Context.Metrics.Requests.Count(r => r.Operation == "check.icmp").ShouldBe(8);
    }

    [Fact]
    public async Task PING_U_015_Child_behind_a_down_parent_reports_unknown_parentDown_then_its_actual_state()
    {
        await using var h = await PingHarness.CreateAsync(new
        {
            defaults = new { downAfter = 1, upAfter = 1 },
            targets = new object[] { new { id = "sw", address = "10.0.0.1" }, new { id = "cam", address = "10.0.0.2", parent = "sw" } },
        });
        await h.StartAsync();
        h.Check.Default = ScriptedCheck.Fail();

        await h.RoundAsync(TimeSpan.Zero);
        h.Advance(TimeSpan.FromSeconds(15));
        await PingHarness.Eventually(() => h.Check.Calls.Count == 2);
        await PingHarness.Eventually(() => h.Context.Sink.DeviceHealths.Count(d => d.Device.NativeId == "cam") >= 2);

        h.Events("sw").ShouldBe(["net.reachability.wentDown"]);
        h.Events("cam").ShouldBeEmpty("no alarm storm behind a failed switch");
        var cam = h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "cam");
        (cam.Connectivity, cam.Reason).ShouldBe((Connectivity.Unknown, "parentDown"));

        h.Check.Enqueue("sw", ScriptedCheck.Ok(1, 0));
        await h.RoundAsync(TimeSpan.FromSeconds(15));
        await PingHarness.Eventually(() => h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "sw").Connectivity == Connectivity.Online);
        h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "cam").Connectivity.ShouldBe(Connectivity.Unknown, "not checked since the switch came back");
        h.Advance(TimeSpan.FromSeconds(15));
        await PingHarness.Eventually(() => h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "cam").Connectivity == Connectivity.Offline);
        h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "cam").Reason.ShouldBeNull();
    }

    [Fact]
    public async Task PING_U_037_What_goes_and_comes_with_its_parent_is_never_reported_down()
    {
        // The camera is checked half an interval after the switch it is behind.
        await using var h = await PingHarness.CreateAsync(new
        {
            defaults = new { downAfter = 2, upAfter = 2 },
            targets = new object[] { new { id = "cam", address = "10.0.0.2", parent = "sw" }, new { id = "sw", address = "10.0.0.1" } },
        });
        await h.StartAsync();
        h.Check.Default = ScriptedCheck.Ok(1, 0);
        await RoundsAsync(2);
        Health("cam").ShouldBe(Connectivity.Online);

        // Everything behind the switch is gone. The camera is the first to have failed twice.
        h.Check.Default = ScriptedCheck.Fail();
        await CamAsync();
        await SwAsync();
        await CamAsync();
        Health("cam").ShouldBe(Connectivity.Online, "the switch fails too: not decided yet");
        await SwAsync();
        (Health("sw"), Health("cam")).ShouldBe((Connectivity.Offline, Connectivity.Unknown));

        // All back. The switch is up again before the camera is.
        h.Check.Default = ScriptedCheck.Ok(1, 0);
        await SwAsync();
        await CamAsync();
        await SwAsync();
        (Health("sw"), Health("cam")).ShouldBe((Connectivity.Online, Connectivity.Unknown));
        await CamAsync();
        Health("cam").ShouldBe(Connectivity.Online);
        h.Context.Sink.DeviceHealths.ShouldNotContain(d => d.Device.NativeId == "cam" && d.Connectivity == Connectivity.Offline);
        h.Events("cam").ShouldBeEmpty();

        // The switch stays gone for one check only, the camera for good: that is its own fault.
        h.Check.Default = ScriptedCheck.Fail();
        await CamAsync();
        await SwAsync();
        await CamAsync();
        Health("cam").ShouldBe(Connectivity.Online);
        h.Check.Enqueue("sw", ScriptedCheck.Ok(1, 0));
        await SwAsync();
        Health("cam").ShouldBe(Connectivity.Offline);
        h.Events("cam").ShouldBe(["net.reachability.wentDown"]);

        Connectivity Health(string id) => h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == id).Connectivity;
        Task CamAsync() => CheckAsync("cam");
        Task SwAsync() => CheckAsync("sw");
        async Task CheckAsync(string id) => await h.Connector.RefreshAsync(
            new RefreshScope([Handle(id)], IncludeServers: false), TestContext.Current.CancellationToken);
        async Task RoundsAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                await CamAsync();
                await SwAsync();
            }
        }
    }

    [Fact]
    public async Task PING_U_034_A_target_that_is_switched_off_is_not_checked_and_masks_nothing()
    {
        await using var h = await PingHarness.CreateAsync(new
        {
            defaults = new { downAfter = 1, upAfter = 1 },
            targets = new object[] { new { id = "sw", address = "10.0.0.1" }, new { id = "cam", address = "10.0.0.2", parent = "sw" } },
        });
        await h.StartAsync();
        h.Check.Enqueue("sw", ScriptedCheck.Fail());
        await h.RoundAsync(TimeSpan.Zero);
        h.Advance(TimeSpan.FromSeconds(15));
        await PingHarness.Eventually(() => h.Context.Sink.DeviceHealths.Any(d => d.Device.NativeId == "cam" && d.Reason == "parentDown"));

        // The switch is down for good, and somebody switches it off: the camera behind it counts for itself.
        var sw = new DeviceKey(PingConnector.ServerNativeId, "sw");
        h.Context.Devices.Disable(sw);
        await h.RoundAsync(TimeSpan.FromSeconds(15));
        await PingHarness.Eventually(() => h.Context.Sink.DeviceHealths.Last(d => d.Device.NativeId == "cam").Connectivity == Connectivity.Online);
        await h.Connector.RefreshAsync(new RefreshScope([Handle(sw)], IncludeServers: false), TestContext.Current.CancellationToken);
        h.Check.Calls.Count(c => c == "sw").ShouldBe(1, "neither the round nor a refresh asks it");

        // On again: its state is reported anew.
        var before = h.Context.Sink.DeviceHealths.Count(d => d.Device == sw);
        h.Context.Devices.Add(Handle(sw));
        await PingHarness.Eventually(() => h.Context.Sink.DeviceHealths.Count(d => d.Device == sw) > before);
        h.Context.Sink.DeviceHealths.Last(d => d.Device == sw).Connectivity.ShouldBe(Connectivity.Online);

        static DeviceHandle Handle(DeviceKey key) => new(key, "net.host", "1.0.0", new Dictionary<string, WpValue>(), []);
    }

    [Fact]
    public async Task PING_U_011_Certificate_expiring_event_once_per_day()
    {
        await using var h = await PingHarness.CreateAsync(Targets(new { id = "web", kind = "http", address = "https://example.test/" }));
        await h.StartAsync();
        h.Check.Default = new CheckResult(true, 10, null, 200, null, 12, null, 10);

        await h.RoundAsync(TimeSpan.Zero);
        await PingHarness.Eventually(() => h.Values("web", "net.httpCheck.certificateExpiresInDays").Count == 1);
        await h.RoundAsync(_round);
        await PingHarness.Eventually(() => h.Values("web", "net.httpCheck.certificateExpiresInDays").Count == 2);
        await h.RoundAsync(TimeSpan.FromDays(1));
        await PingHarness.Eventually(() => h.Values("web", "net.httpCheck.certificateExpiresInDays").Count == 3);

        var events = h.Context.Sink.Events.Where(e => e.EventPath == "net.httpCheck.certificateExpiring").ToList();
        events.Count.ShouldBe(2);
        events[0].Payload!["days"].ShouldBe(WpValue.Int(12));
        h.Values("web", "net.httpCheck.lastError")[^1].ShouldBe(WpValue.String(string.Empty));
    }

    [Fact]
    public async Task PING_U_017_Health_refresh_command_runs_an_immediate_check()
    {
        await using var h = await PingHarness.CreateAsync(Targets(new { id = "a", address = "10.0.0.1" }));
        await h.StartAsync();

        var result = await h.Connector.ExecuteAsync(Refresh("a"), CancellationToken.None);

        result.Outcome.ShouldBe(CommandOutcome.Succeeded);
        h.Check.Calls.ShouldBe(["a"]);
        h.Context.Gate.ExecutedPriorities.ShouldBe([CommandPriority.Normal]);
        h.Values("a", "net.reachability.rtt").ShouldHaveSingleItem();

        (await h.Connector.ExecuteAsync(Refresh("nope"), CancellationToken.None)).Outcome.ShouldBe(CommandOutcome.Failed);
        (await h.Connector.ExecuteAsync(Refresh("a") with { Command = "switch.on" }, CancellationToken.None)).Outcome.ShouldBe(CommandOutcome.NotSupported);

        await h.Connector.RefreshAsync(new RefreshScope([Handle("a")], false), CancellationToken.None);
        h.Check.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task PING_U_018_Connection_test_reports_steps_and_unreachable_targets_as_warnings()
    {
        await using var h = await PingHarness.CreateAsync(Targets(
            new { id = "ok", address = "10.0.0.1" },
            new { id = "off", address = "10.0.0.2" },
            new { id = "named", kind = "tcp", address = "nvr.example.test", port = 554 }));
        h.Check.Enqueue("off", ScriptedCheck.Fail());

        var result = await h.Connector.TestAsync(CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.Message!.Key.ShouldBe(PingMessages.TestSummary);
        result.Message.Args["reachable"].ShouldBe(2);
        result.Message.Args["unreachable"].ShouldBe(1);
        var steps = result.Identity!.Extra;
        steps["step.resolution"].ShouldBe("warning: not resolved (named)");
        steps["step.icmp"].ShouldBe("permitted");
        steps["target.ok"].ShouldStartWith("reachable in");
        steps["target.off"].ShouldBe("warning: unreachable (timeout)");

        h.Echo.Hosts["nvr.example.test"] = [IPAddress.Parse("10.0.0.3")];
        (await h.Connector.TestAsync(CancellationToken.None)).Identity!.Extra["step.resolution"].ShouldBe("ok");
    }

    [Fact]
    public async Task PING_U_018_Connection_test_fails_when_icmp_is_not_permitted()
    {
        await using var h = await PingHarness.CreateAsync(Targets(new { id = "a", address = "10.0.0.1" }));
        h.Echo.NotPermitted = true;

        var result = await h.Connector.TestAsync(CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.Failure.ShouldBe(FailureCategory.RefusedBySystem);
        result.Message!.Key.ShouldBe(PingMessages.IcmpNotPermitted);
        h.Logs.WithEventId(5101).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task PING_U_019_Diagnostics_actions_return_their_results()
    {
        await using var h = await PingHarness.CreateAsync(Targets(new { id = "a", address = "10.0.0.9" }, new { id = "b", address = "10.0.0.8" }));
        await h.StartAsync();
        h.Check.Enqueue("a", ScriptedCheck.Ok(12.34, 0));
        h.Echo.Hops = hop => hop < 3
            ? new EchoReply(false, hop, TtlExpired: true, From: IPAddress.Parse("10.1.0." + hop))
            : new EchoReply(true, 3, From: IPAddress.Parse("10.0.0.9"));
        h.Echo.Hosts["printer.example.test"] = [IPAddress.Parse("10.0.0.7")];
        static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

        var check = (await h.Connector.RunActionAsync(PingConnector.CheckNowAction, Args(new { targetId = "a" }), CancellationToken.None)).Value;
        (check.Key, check.Args["success"], check.Args["timeMs"]).ShouldBe((PingMessages.CheckNowResult, true, 12.34));
        h.Values("a", "net.reachability.rtt").ShouldBeEmpty("checkNow is raw: no state change");

        var trace = (await h.Connector.RunActionAsync(PingConnector.TracerouteAction, Args(new { targetId = "a", maxHops = 5 }), CancellationToken.None)).Value;
        (trace.Args["reached"], trace.Args["hopCount"]).ShouldBe((true, 3));
        trace.Args["hops"].ShouldBe("1 10.1.0.1 1 ms\n2 10.1.0.2 2 ms\n3 10.0.0.9 3 ms");

        var resolve = (await h.Connector.RunActionAsync(PingConnector.ResolveAction, Args(new { address = "printer.example.test" }), CancellationToken.None)).Value;
        resolve.Args["addresses"].ShouldBe("10.0.0.7");
        (await h.Connector.RunActionAsync(PingConnector.ResolveAction, Args(new { address = "nowhere.test" }), CancellationToken.None))
            .Value.Key.ShouldBe(PingMessages.ResolveFailed);

        var summary = (await h.Connector.RunActionAsync(PingConnector.SummaryAction, default, CancellationToken.None)).Value;
        (summary.Args["unknown"], summary.Args["up"], summary.Args["roundsSkipped"]).ShouldBe((2, 0, 0L));

        var unknownTarget = await h.Connector.RunActionAsync(PingConnector.CheckNowAction, Args(new { targetId = "zz" }), CancellationToken.None);
        unknownTarget.Error.FieldErrors.ShouldHaveSingleItem().Code.Value.ShouldBe(PingConnector.UnknownTargetCode);
        (await h.Connector.RunActionAsync("reboot", default, CancellationToken.None)).Error.FieldErrors.ShouldHaveSingleItem()
            .Code.Value.ShouldBe(PingConnector.UnknownActionCode);

        var items = await h.Connector.GetDiagnosticsAsync(CancellationToken.None);
        items.Select(i => i.Id).ShouldBe(["up", "degraded", "down", "unknown", "roundsSkipped", "averageCheckMs"]);
        items.Single(i => i.Id == "unknown").Value.ShouldBe(WpValue.Int(2));
        items.ShouldAllBe(i => PingMessages.All.Contains(i.Label.Key));
    }

    [Fact]
    public async Task SCM_U_042_Manifest_declares_the_actions_the_connector_runs()
    {
        var declared = DeclaredActions();
        declared.Select(a => a.Id).ShouldBe([PingConnector.CheckNowAction, PingConnector.TracerouteAction, PingConnector.ResolveAction, PingConnector.SummaryAction], ignoreOrder: true);

        // Each one is known, and asks for exactly the arguments declared as required.
        await using var h = await PingHarness.CreateAsync(Targets(new { id = "a", address = "10.0.0.9" }));
        await h.StartAsync();
        foreach (var (id, parameters) in declared)
        {
            var result = await h.Connector.RunActionAsync(id, JsonSerializer.SerializeToElement(new { }), CancellationToken.None);
            var required = parameters is { } p && p.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(n => "/" + n.GetString()).ToList() : [];
            (result.IsSuccess ? [] : result.Error.FieldErrors.Select(e => e.Path)).ShouldBe(required, id);
        }
    }

    /// <summary>The connector's <c>diagnosticActions</c> in the package's manifest.</summary>
    private static List<(string Id, JsonElement? Parameters)> DeclaredActions()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "global.json")))
        {
            root = root.Parent!;
        }

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "src", "integrations", "Watchpoint.Integration.Ping", "manifest.json")));
        return [.. manifest.RootElement.GetProperty("connectors")[0].GetProperty("diagnosticActions").EnumerateArray()
            .Select(a => (a.GetProperty("id").GetString()!, a.TryGetProperty("parameters", out var p) ? p.Clone() : (JsonElement?)null))];
    }

    [Fact]
    public async Task PING_U_031_The_protocol_trace_shows_each_check_and_no_credential_of_a_url()
    {
        await using var h = await PingHarness.CreateAsync(new
        {
            targets = new object[]
            {
                new { id = "web", name = "Web", kind = "http", address = "https://operator:s3cr3t-pass@service.test/health?key=s3cr3t-key" },
            },
        });
        await h.Connector.CheckOnceAsync("web", TestContext.Current.CancellationToken);

        var lines = h.Logs.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Trace).Select(e => e.RenderedMessage).ToList();
        lines.ShouldContain(l => l.Contains("SENT", StringComparison.Ordinal) && l.Contains("HTTP GET https://service.test/health", StringComparison.Ordinal));
        lines.ShouldContain(l => l.Contains("RECEIVED", StringComparison.Ordinal) && l.Contains("http https://service.test/health: ok", StringComparison.Ordinal));
        lines.ShouldAllBe(l => !l.Contains("s3cr3t", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PING_U_032_A_target_checked_once_an_hour_leaves_no_silence_a_check_that_hangs_does()
    {
        await using var h = await PingHarness.CreateAsync(Targets(new { id = "a", address = "10.0.0.1", interval = "PT1H" }));
        await h.StartAsync();
        int Connected() => h.Context.Health.History.Count(r => r.Status == ConnectionStatus.Connected);

        await h.RoundAsync(TimeSpan.Zero);
        await PingHarness.Eventually(() => h.Values("a", "net.reachability.rtt").Count == 1);
        await PingHarness.Eventually(() =>
        {
            h.Advance(TimeSpan.FromMinutes(1));
            return Connected() > 3;
        });
        for (var minute = 0; minute < 30; minute++)
        {
            var before = Connected();
            h.Advance(TimeSpan.FromMinutes(1));
            Connected().ShouldBe(before + 1, "each minute until the next check");
        }

        h.Check.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await h.RoundAsync(TimeSpan.FromHours(1));
        await PingHarness.Eventually(() => h.Check.Calls.Count == 2);
        var hung = Connected();
        for (var minute = 0; minute < 40; minute++)
        {
            h.Advance(TimeSpan.FromMinutes(1));
        }

        Connected().ShouldBe(hung, "the check does not end");
    }
}
