using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Snmp;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.IntegrationHost.Context;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Protobuf;
using Watchpoint.Kernel.Values;
using Xunit;
using CommandOutcome = Watchpoint.Integration.Abstractions.Model.CommandOutcome;
using CommandPriority = Watchpoint.Integration.Abstractions.Model.CommandPriority;
using ConnectorMessage = Watchpoint.Integration.Abstractions.Model.ConnectorMessage;
using DeviceHandle = Watchpoint.Integration.Abstractions.Model.DeviceHandle;
using DeviceKey = Watchpoint.Integration.Abstractions.Model.DeviceKey;
using FailureCategory = Watchpoint.Integration.Abstractions.Model.FailureCategory;
using ModelConnectionStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>The host link between the node and an isolated host (IHO §5), over a real local endpoint with in-process hosts.</summary>
public sealed class HostLinkTests
{
    private static readonly DeviceKey _door = new("srv", "door-1");

    [Fact]
    public async Task IHO_U_003_Handshake_negotiates_the_highest_shared_version()
    {
        var ct = TestContext.Current.CancellationToken;
        var launched = new TaskCompletionSource<HostLaunch>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await HostHarness.StartAsync(host: FakeHost(launched));
        var session = harness.Manager.GetSessionAsync("pkg:a@1", ct);
        var launch = await launched.Task.WaitAsync(ct);

        using var link = harness.Open();
        await link.SendHelloAsync(launch, min: 1, max: 7);
        var welcome = (await link.ReadAsync(ct))!.Welcome;

        welcome.Accepted.ShouldBeTrue();
        welcome.Protocol.ShouldBe(1u);
        welcome.SessionId.ShouldNotBeNullOrEmpty();
        welcome.Limits.MaxBatchItems.ShouldBe((uint)harness.Options.MaxBatchItems);
        (await session).HostId.ShouldBe(launch.HostId);
    }

    [Fact]
    public async Task IHO_U_003_Unsupported_version_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var launched = new TaskCompletionSource<HostLaunch>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await HostHarness.StartAsync(host: FakeHost(launched));
        var session = harness.Manager.GetSessionAsync("pkg:a@1", ct);
        var launch = await launched.Task.WaitAsync(ct);

        using var link = harness.Open();
        await link.SendHelloAsync(launch, min: 2, max: 3);
        var welcome = (await link.ReadAsync(ct))!.Welcome;

        welcome.Accepted.ShouldBeFalse();
        welcome.Refusal.Code.ShouldBe(HostingErrors.ProtocolVersionUnsupported);
        (await link.ReadAsync(ct)).ShouldBeNull("the node ends the call after a refusal");
        var error = await Should.ThrowAsync<HostLinkException>(() => session);
        error.Code.ShouldBe(HostingErrors.ProtocolVersionUnsupported);
        error.Failure.ShouldBe(FailureCategory.IncompatibleVersion);
    }

    [Fact]
    public async Task IHO_U_003_Unknown_host_or_wrong_or_reused_token_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var launched = new TaskCompletionSource<HostLaunch>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await HostHarness.StartAsync(host: FakeHost(launched));
        _ = harness.Manager.GetSessionAsync("pkg:a@1", ct);
        var launch = await launched.Task.WaitAsync(ct);

        foreach (var hello in new[] { launch with { Token = "wrong" }, launch with { HostId = Guid.NewGuid().ToString() } })
        {
            using var refused = harness.Open();
            await refused.SendHelloAsync(hello);
            var welcome = (await refused.ReadAsync(ct))!.Welcome;
            welcome.Accepted.ShouldBeFalse();
            welcome.Refusal.Code.ShouldBe(HostingErrors.SessionRefused);
        }

        using var first = harness.Open();
        await first.SendHelloAsync(launch);
        (await first.ReadAsync(ct))!.Welcome.Accepted.ShouldBeTrue();

        using var replay = harness.Open();
        await replay.SendHelloAsync(launch);
        (await replay.ReadAsync(ct))!.Welcome.Refusal.Code.ShouldBe(HostingErrors.SessionRefused, "the token is one-time");
    }

    [Fact]
    public void IHO_U_004_Timeouts_per_request_kind()
    {
        RequestTimeouts.Of(Request.KindOneofCase.Initialize).ShouldBe(TimeSpan.FromSeconds(30));
        RequestTimeouts.Of(Request.KindOneofCase.Start).ShouldBe(TimeSpan.FromSeconds(30));
        RequestTimeouts.Of(Request.KindOneofCase.Stop).ShouldBe(TimeSpan.FromSeconds(20));
        RequestTimeouts.Of(Request.KindOneofCase.Describe).ShouldBe(TimeSpan.FromMinutes(5));
        RequestTimeouts.Of(Request.KindOneofCase.Discover).ShouldBe(TimeSpan.FromMinutes(5));
        RequestTimeouts.Of(Request.KindOneofCase.Test).ShouldBe(TimeSpan.FromSeconds(45));
        RequestTimeouts.Of(Request.KindOneofCase.Refresh).ShouldBe(TimeSpan.FromSeconds(60));
        RequestTimeouts.Of(Request.KindOneofCase.Dispose).ShouldBe(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task IHO_U_004_Replies_are_correlated_by_request_id_and_late_ones_time_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var launched = new TaskCompletionSource<HostLaunch>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await HostHarness.StartAsync(host: FakeHost(launched));
        var sessionTask = harness.Manager.GetSessionAsync("pkg:a@1", ct);
        using var link = harness.Open();
        await link.SendHelloAsync(await launched.Task.WaitAsync(ct));
        await link.ReadAsync(ct);
        var session = await sessionTask;

        var describe = session.RequestAsync(new Request { InstanceId = "i", Describe = new Empty() }, TimeSpan.FromSeconds(10), null, ct);
        var test = session.RequestAsync(new Request { InstanceId = "i", Test = new Empty() }, TimeSpan.FromSeconds(10), null, ct);
        var first = (await link.ReadUntilAsync(m => m.Request is not null, ct)).Request;
        var second = (await link.ReadUntilAsync(m => m.Request is not null, ct)).Request;
        first.Id.ShouldNotBe(second.Id);

        // Answered in reverse order: each caller still gets its own reply.
        await link.SendAsync(new HostToNode { Reply = new Reply { RequestId = second.Id, Test = new HostProtocol.TestResult { Success = true } } });
        await link.SendAsync(new HostToNode { Reply = new Reply { RequestId = first.Id, Inventory = new Inventory { IsComplete = true } } });
        (await describe).Inventory.IsComplete.ShouldBeTrue();
        (await test).Test.Success.ShouldBeTrue();

        // A reply that does not come in time fails the call; the host is asked to cancel the request.
        var late = session.RequestAsync(new Request { InstanceId = "i", Describe = new Empty() }, TimeSpan.FromMilliseconds(300), null, ct);
        var sent = (await link.ReadUntilAsync(m => m.Request is not null, ct)).Request;
        var timeout = await Should.ThrowAsync<HostLinkException>(() => late);
        timeout.Code.ShouldBe(HostingErrors.LinkTimeout);
        timeout.Failure.ShouldBe(FailureCategory.Timeout);
        (await link.ReadUntilAsync(m => m.Request is { KindCase: Request.KindOneofCase.Cancel }, ct)).Request.Cancel.ShouldBe(sent.Id);
    }

    [Fact]
    public async Task IHO_U_006_Batches_are_eager_one_in_flight_and_bounded()
    {
        List<ObservationBatch> sent = [];
        var batcher = new ObservationBatcher(m => sent.Add(m.Observations), maxBatchItems: 2, maxBuffered: 100);

        for (var i = 0; i < 5; i++)
        {
            batcher.Enqueue(Item("a", i));
        }

        sent.Count.ShouldBe(1, "the first item leaves at once; the rest wait for its ack");
        sent[0].Items.Count.ShouldBe(1);
        var flush = batcher.FlushAsync("a", CancellationToken.None).AsTask();

        batcher.OnAck(Ack(1, "a", accepted: 1));
        sent.Count.ShouldBe(2);
        sent[1].Items.Count.ShouldBe(2, "at most MaxBatchItems per batch");
        flush.IsCompleted.ShouldBeFalse("items reported before the flush are not all acknowledged");

        batcher.OnAck(Ack(2, "a", accepted: 2));
        batcher.OnAck(Ack(3, "a", accepted: 1, unknown: 1));
        (await flush.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ShouldBe(new SinkFlushResult(4, 0, 1));
        sent.SelectMany(b => b.Items).Select(o => o.Property.Value.IntValue).ShouldBe([0, 1, 2, 3, 4]);
    }

    [Fact]
    public void IHO_U_006_A_full_buffer_keeps_the_newest_value_of_a_property_in_place()
    {
        List<ObservationBatch> sent = [];
        var batcher = new ObservationBatcher(m => sent.Add(m.Observations), maxBatchItems: 10, maxBuffered: 3);
        for (var i = 0; i < 6; i++)
        {
            batcher.Enqueue(Item("a", i));
        }

        batcher.Dropped.ShouldBe(0);
        batcher.OnAck(Ack(1, "a", accepted: 1));
        sent[1].Items.Select(o => o.Property.Value.IntValue).ShouldBe([1, 2, 5]);
    }

    [Fact]
    public async Task IHO_U_006_Flush_in_the_host_completes_after_the_node_sink_flushed()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        using var inner = HostHarness.Context();
        var node = new CountingContext(inner);
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        var sink = probe.Context!.Sink;
        for (var i = 0; i < 1200; i++)
        {
            sink.ReportProperty(_door, "p.value", WpValue.Int(i));
        }

        var result = await sink.FlushAsync(ct);

        result.Accepted.ShouldBe(1200);
        inner.Sink.Properties.Select(p => p.Value).ShouldBe(Enumerable.Range(0, 1200).Select(i => WpValue.Int(i)), "in order, none lost");
        node.CountingSink.Flushes.ShouldBeGreaterThanOrEqualTo(3, "every batch is flushed to the node sink before its ack");
        harness.Sessions.Single().Observations.BatchesSent.ShouldBeGreaterThanOrEqualTo(3ul);
    }

    [Fact]
    public async Task IHO_U_007_Unknown_devices_are_counted_through_the_bridge()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        using var inner = HostHarness.Context();
        (await connector.InitializeAsync(new CountingContext(inner), ct)).IsSuccess.ShouldBeTrue();

        var sink = probe.Context!.Sink;
        sink.ReportProperty(_door, "p.value", WpValue.Int(1));
        sink.ReportProperty(new DeviceKey("srv", "unknown-1"), "p.value", WpValue.Int(2));
        sink.ReportEvent(new DeviceKey("srv", "unknown-2"), "p.happened");

        (await sink.FlushAsync(ct)).ShouldBe(new SinkFlushResult(1, 0, 2));
    }

    [Fact]
    public async Task IHO_U_008_Device_map_is_pushed_full_then_as_deltas()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        using var node = HostHarness.Context();
        node.Devices.Add(Handle("door-1"));
        node.Devices.Add(Handle("door-2"));
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        var devices = probe.Context!.Devices;
        devices.All.Select(d => d.Key.NativeId).Order().ShouldBe(["door-1", "door-2"]);
        devices.TryGet(new DeviceKey("srv", "door-1"), out var handle).ShouldBeTrue();
        handle!.Attributes["floor"].ShouldBe(WpValue.Int(1));

        var changes = new List<DeviceMapChangedEventArgs>();
        devices.Changed += (_, e) => changes.Add(e);
        node.Devices.Add(Handle("door-3"));
        node.Devices.Add(Handle("door-1", floor: 2));
        node.Devices.Remove(new DeviceKey("srv", "door-2"));

        await WaitUntilAsync(() => changes.Count == 3, ct);
        changes[0].Added.Single().Key.NativeId.ShouldBe("door-3");
        changes[1].Updated.Single().Attributes["floor"].ShouldBe(WpValue.Int(2));
        changes[2].Removed.Single().NativeId.ShouldBe("door-2");
        devices.All.Select(d => d.Key.NativeId).Order().ShouldBe(["door-1", "door-3"]);
    }

    [Fact]
    public async Task IHO_U_087_The_connector_in_the_host_learns_which_devices_are_switched_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        using var node = HostHarness.Context();
        node.Devices.Add(Handle("door-1"));
        node.Devices.Disable(new DeviceKey("srv", "door-2"));
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();
        var devices = probe.Context!.Devices;
        devices.Disabled.ShouldHaveSingleItem().ShouldBe(new DeviceKey("srv", "door-2"), "from the start");

        node.Devices.Disable(new DeviceKey("srv", "door-1"));
        await WaitUntilAsync(() => devices.Disabled.Count == 2, ct);
        await WaitUntilAsync(() => devices.All.Count == 0, ct);
        node.Devices.Disable(new DeviceKey("srv", "door-3"));
        await WaitUntilAsync(() => devices.Disabled.Count == 3, ct); // one that was off when it was imported

        node.Devices.Add(Handle("door-1"));
        await WaitUntilAsync(() => devices.All.Count == 1, ct);
        devices.Disabled.Select(k => k.NativeId).Order().ShouldBe(["door-2", "door-3"]);
    }

    [Fact]
    public async Task IHO_U_009_Store_bridge_get_set_delete_and_limits()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        using var inner = HostHarness.Context();
        var store = new LimitedStore();
        (await connector.InitializeAsync(new CountingContext(inner) { StoreOverride = store }, ct)).IsSuccess.ShouldBeTrue();

        var hosted = probe.Context!.Store;
        (await hosted.GetAsync("cursor", ct)).ShouldBeNull();
        await hosted.SetAsync("cursor", "42"u8.ToArray(), ct);
        store.Values["cursor"].ShouldBe("42"u8.ToArray());
        (await hosted.GetAsync("cursor", ct)).ShouldBe("42"u8.ToArray());
        await hosted.DeleteAsync("cursor", ct);
        (await hosted.GetAsync("cursor", ct)).ShouldBeNull();

        var limit = await Should.ThrowAsync<InvalidOperationException>(async () => await hosted.SetAsync("big", new byte[17], ct));
        limit.Message.ShouldStartWith("irt.store.limit");
        store.Values.ContainsKey("big").ShouldBeFalse();
    }

    [Fact]
    public async Task IHO_U_010_Secret_bridge_refuses_undeclared_fields_and_zeroes_values()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector(HostHarness.Spec(secretFields: ["password"]));
        using var node = HostHarness.Context(secrets: new Dictionary<string, string> { ["password"] = "s3cret!", ["apiKey"] = "other" });
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        using (var secret = await probe.Context!.Secrets.GetAsync("password", ct))
        {
            secret!.UseAsString(s => s).ShouldBe("s3cret!");
        }

        var refused = await Should.ThrowAsync<UnauthorizedAccessException>(async () => await probe.Context.Secrets.GetAsync("apiKey", ct));
        refused.Message.ShouldStartWith(HostingErrors.SecretUndeclared);

        var wire = Google.Protobuf.ByteString.CopyFromUtf8("s3cret!");
        HostSecrets.Zero(wire);
        wire.ToByteArray().ShouldAllBe(b => b == 0, "the received bytes are cleared once copied into the secret");
    }

    [Fact]
    public async Task IHO_U_088_A_field_that_is_a_prefix_gives_the_secrets_of_its_family_and_no_other()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector(HostHarness.Spec(secretFields: ["user", "token"]) with { SecretPatterns = ["user"] });
        using var node = HostHarness.Context(secrets: new Dictionary<string, string> { ["user:gate"] = "s3cret!", ["token:gate"] = "other", ["users:gate"] = "other", ["user:"] = "other" });
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        using (var secret = await probe.Context!.Secrets.GetAsync("user:gate", ct))
        {
            secret!.UseAsString(s => s).ShouldBe("s3cret!");
        }

        (await probe.Context.Secrets.GetAsync("user:yard", ct)).ShouldBeNull("declared, and not set");
        foreach (var field in new[] { "token:gate", "users:gate", "user:" })
        {
            await Should.ThrowAsync<UnauthorizedAccessException>(async () => await probe.Context.Secrets.GetAsync(field, ct), field);
        }
    }

    [Fact]
    public async Task IHO_U_088_The_SNMP_connector_in_a_host_asks_an_agent_with_its_community()
    {
        var ct = TestContext.Current.CancellationToken;
        using var agent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var settings = JsonSerializer.SerializeToElement(new { agents = new[] { new { id = "sw1", address = "127.0.0.1", port = ((IPEndPoint)agent.Client.LocalEndPoint!).Port } } });
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "src", "integrations", "Watchpoint.Integration.Snmp", "manifest.json"), ct));
        var fields = manifest.RootElement.GetProperty("connectors")[0].GetProperty("secretsSchema").GetProperty("fields").EnumerateArray().ToList();
        await using var harness = await HostHarness.StartAsync(_ => new SnmpConnector());
        await using var connector = harness.Connector(HostHarness.Spec(settings: settings, secretFields: [.. fields.Select(f => f.GetProperty("id").GetString()!)]) with
        {
            SecretPatterns = [.. fields.Where(f => f.GetProperty("pattern").GetBoolean()).Select(f => f.GetProperty("id").GetString()!)],
        });
        using var node = HostHarness.Context(settings, new Dictionary<string, string> { ["community:default"] = "s3cret-community" });
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        using var enough = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var test = connector.TestAsync(enough.Token).AsTask();
        var request = agent.ReceiveAsync(ct).AsTask();
        (await Task.WhenAny(request, test)).ShouldBe(request, "the agent is asked");

        Encoding.ASCII.GetString((await request).Buffer).ShouldContain("s3cret-community");
        await enough.CancelAsync();
        await test.ContinueWith(_ => { }, ct, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static string RepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "global.json")))
        {
            folder = folder.Parent!;
        }

        return folder.FullName;
    }

    [Fact]
    public async Task IHO_U_011_Health_metrics_and_logs_reach_the_node_with_secrets_masked()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector(HostHarness.Spec(secretFields: ["password"]));
        using var logs = new TestLogCollector();
        using var loggers = new TestLoggerFactory(logs);
        using var node = new Integration.Testing.Fakes.TestConnectorContext(
            System.Text.Json.JsonSerializer.SerializeToElement(new { }), new FakeTimeProvider(), new Dictionary<string, string> { ["password"] = "hunter2" }, loggers);
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();
        var hosted = probe.Context!;

        hosted.Health.Report(ModelConnectionStatus.Degraded, ConnectorMessage.Of("slowPolls", ("count", 3)));
        hosted.Metrics.CountRequest("poll", true, TimeSpan.FromMilliseconds(12));
        hosted.Metrics.SetGauge("queue_depth", 7);
        Should.Throw<ArgumentException>(() => hosted.Metrics.SetGauge("Bad Name", 1));
        using (await hosted.Secrets.GetAsync("password", ct))
        {
            // Read once: the host now masks it.
        }

        hosted.Logging.CreateLogger("Vendor.Acme.Poller").Log(LogLevel.Warning, new EventId(12, "PollFailed"), "Login with hunter2 failed", null, static (s, _) => s);

        await WaitUntilAsync(() => node.Health.Status == ModelConnectionStatus.Degraded && node.Metrics.Gauges.ContainsKey("queue_depth") && logs.Entries.Count > 0, ct);
        node.Health.Reason!.Key.ShouldBe("slowPolls");
        node.Metrics.Requests.Single().ShouldBe(new Integration.Testing.Fakes.RecordedRequestMetric("poll", true, TimeSpan.FromMilliseconds(12)));
        node.Metrics.Gauges["queue_depth"].ShouldBe(7);
        var entry = logs.Entries.Single(e => e.EventId == 12);
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Category.ShouldBe($"Watchpoint.Connector.{node.Connection.PackageId}");
        entry.RenderedMessage.ShouldNotContain("hunter2");
    }

    [Fact]
    public void IHO_U_011_Logs_are_capped_per_instance_and_second()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        List<LogBatch> sent = [];
        var shipper = new LogShipper(m => sent.Add(m.Logs), eventsPerSecond: 3, time);
        for (var i = 0; i < 5; i++)
        {
            shipper.Ship(new LogEvent { InstanceId = "a", Message = $"m{i}" });
        }

        shipper.Ship(new LogEvent { InstanceId = "b", Message = "other instance" });
        sent.Count.ShouldBe(4);
        shipper.Dropped.ShouldBe(2);

        time.Advance(TimeSpan.FromSeconds(1));
        shipper.Ship(new LogEvent { InstanceId = "a", Message = "next second" });
        sent[^1].Dropped["a"].ShouldBe(2ul, "the next event shipped says how many were dropped");
    }

    [Fact]
    public async Task IHO_U_013_Execute_is_cancelled_in_the_host_at_its_deadline()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new CommandProbeConnector { CommandDelay = TimeSpan.FromMinutes(5) };
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        using var node = HostHarness.Context();
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        var command = new ConnectorCommand(Guid.NewGuid(), Handle("door-1"), "openable.open", new Dictionary<string, WpValue>(),
            DateTimeOffset.UtcNow.AddMilliseconds(500), 1, CommandPriority.Normal);
        var started = DateTimeOffset.UtcNow;
        var execute = connector.ExecuteAsync(command, ct).AsTask();

        (await probe.CommandStarted.Task.WaitAsync(ct)).CommandId.ShouldBe(command.CommandId);
        (await probe.CommandCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct)).ShouldBeTrue("the host cancels the connector's token at the deadline");
        await Should.ThrowAsync<OperationCanceledException>(() => execute);
        (DateTimeOffset.UtcNow - started).ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task IHO_U_014_Link_drop_fails_pending_requests_as_connection_down_without_resend()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new CommandProbeConnector { CommandDelay = TimeSpan.FromMinutes(5) };
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        using var node = HostHarness.Context();
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        var command = new ConnectorCommand(Guid.NewGuid(), Handle("door-1"), "openable.open", new Dictionary<string, WpValue>(),
            DateTimeOffset.UtcNow.AddMinutes(1), 1, CommandPriority.Normal);
        var execute = connector.ExecuteAsync(command, ct).AsTask();
        await probe.CommandStarted.Task.WaitAsync(ct);

        harness.Launcher.Hosts.Single().Kill();
        var result = await execute.WaitAsync(TimeSpan.FromSeconds(10), ct);

        result.Outcome.ShouldBe(CommandOutcome.Failed);
        result.Failure.ShouldBe(FailureCategory.ConnectionDown);
        result.Message!.Key.ShouldBe("hostLink");
        await WaitUntilAsync(() => node.Health.Status == ModelConnectionStatus.Disconnected, ct);
        node.Health.Reason!.Key.ShouldBe("hostRestarted");
        harness.Launcher.Launches.Count.ShouldBe(1, "nothing is resent: no new host was started for the lost command");
    }

    [Fact]
    public async Task IHO_U_027_A_connector_exception_in_the_host_is_named_with_its_own_type()
    {
        var ct = TestContext.Current.CancellationToken;
        var hosted = new ProbeConnector { OnStart = () => throw new InvalidOperationException("device refused the session") };
        await using var harness = await HostHarness.StartAsync(_ => hosted);
        await using var connector = harness.Connector();
        using var node = HostHarness.Context();
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        var fault = await Should.ThrowAsync<HostLinkException>(async () => await connector.StartAsync(ct));

        // The connection's fault reason names the connector's exception, as for an in-process connector (IRT-I-012).
        fault.Code.ShouldBe("iho.connector.fault");
        HostingErrors.ExceptionTypeOf(fault).ShouldBe(nameof(InvalidOperationException));
        HostingErrors.ExceptionTypeOf(new TimeoutException()).ShouldBe(nameof(TimeoutException));
    }

    [Fact]
    public async Task IHO_U_027_Reported_features_match_the_connector_interfaces()
    {
        var ct = TestContext.Current.CancellationToken;
        Integration.Abstractions.IConnector hosted = new CommandProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => hosted);
        await using var commands = harness.Connector();
        using var node = HostHarness.Context();
        (await commands.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        commands.Features.ShouldBe(ConnectorFeatures.Of(hosted), ignoreOrder: true);
        ConnectorFeatures.Has<Integration.Abstractions.Features.ICommandExecutor>(commands).ShouldBeTrue();
        ConnectorFeatures.Has<Integration.Abstractions.Features.IStateRefresh>(commands).ShouldBeTrue();
        ConnectorFeatures.Has<Integration.Abstractions.Features.IDiscovery>(commands).ShouldBeFalse("the proxy implements it, the hosted connector does not");

        hosted = new ProbeConnector();
        await using var plain = harness.Connector();
        using var plainNode = HostHarness.Context();
        (await plain.InitializeAsync(plainNode, ct)).IsSuccess.ShouldBeTrue();
        plain.Features.ShouldBeEmpty();
        var refused = await Should.ThrowAsync<HostLinkException>(async () => await plain.DiscoverAsync(new Progress<Integration.Abstractions.Features.DiscoveryProgress>(), ct));
        refused.Code.ShouldBe("iho.feature.not_implemented");
    }

    [Fact]
    public async Task IHO_U_058_A_held_report_delays_only_the_flush_of_its_own_device()
    {
        var ct = TestContext.Current.CancellationToken;
        var probes = new System.Collections.Concurrent.ConcurrentQueue<ProbeConnector>();
        await using var harness = await HostHarness.StartAsync(_ =>
        {
            var probe = new ProbeConnector();
            probes.Enqueue(probe);
            return probe;
        });
        var held = new DeviceKey("srv", "new");
        await using var connector = harness.Connector();
        await using var other = harness.Connector();
        using var inner = HostHarness.Context();
        using var otherContext = HostHarness.Context();
        var node = new HoldingSink(inner.Sink, held);
        (await connector.InitializeAsync(new CountingContext(inner) { SinkOverride = node }, ct)).IsSuccess.ShouldBeTrue();
        (await other.InitializeAsync(otherContext, ct)).IsSuccess.ShouldBeTrue();
        harness.Sessions.Count.ShouldBe(1, "both connections run in one host");
        var sink = probes.First().Context!.Sink;
        var otherSink = probes.Last().Context!.Sink;

        sink.ReportEvent(held, "p.happened");
        sink.ReportEvent(_door, "p.happened");
        var waiting = sink.FlushAsync([held, _door], ct).AsTask();
        await sink.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        for (var i = 0; i < 3; i++)
        {
            sink.ReportEvent(_door, "p.happened");
            await sink.FlushAsync([_door], ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            otherSink.ReportEvent(held, "p.happened");
            await otherSink.FlushAsync([held], ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        waiting.IsCompleted.ShouldBeFalse("the node still holds the report: a crash now loses it");
        node.Settle();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task IHO_U_070_Reports_of_a_partition_without_an_owner_are_named_apart_and_delay_no_others()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        var stuck = new DeviceKey("srv", "stuck");
        await using var connector = harness.Connector();
        using var inner = HostHarness.Context();
        var node = new HoldingSink(inner.Sink, stuck) { WaitsForOwner = true };
        (await connector.InitializeAsync(new CountingContext(inner) { SinkOverride = node }, ct)).IsSuccess.ShouldBeTrue();
        var sink = probe.Context!.Sink;

        sink.ReportEvent(stuck, "p.happened");
        sink.ReportEvent(_door, "p.happened");
        var waiting = sink.FlushAsync([stuck], ct).AsTask();
        await sink.FlushAsync([_door], ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        sink.ReportEvent(_door, "p.happened");
        await sink.FlushAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        waiting.IsCompleted.ShouldBeFalse("the report is not in the event log: a crash now loses it");

        node.Settle();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task IHO_U_052_A_flush_for_a_held_device_is_cancelled_when_the_connection_stops()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        var held = new DeviceKey("srv", "new");
        var connector = harness.Connector();
        using var inner = HostHarness.Context();
        var node = new HoldingSink(inner.Sink, held);
        (await connector.InitializeAsync(new CountingContext(inner) { SinkOverride = node }, ct)).IsSuccess.ShouldBeTrue();
        var sink = probe.Context!.Sink;
        sink.ReportEvent(held, "p.happened");
        await sink.FlushAsync(ct);
        var waiting = sink.FlushAsync([held], ct).AsTask();

        await connector.StopAsync(ct);
        waiting.IsCompleted.ShouldBeFalse();
        await connector.DisposeAsync();
        node.Close();

        await Should.ThrowAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10), ct));
    }

    [Fact]
    public async Task IHO_U_054_The_node_reports_a_resent_observation_under_the_same_id()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await HostHarness.StartAsync(_ => new ProbeConnector());
        await using var connector = harness.Connector();
        using var inner = HostHarness.Context();
        var node = new HoldingSink(inner.Sink, new DeviceKey("srv", "new"));
        (await connector.InitializeAsync(new CountingContext(inner) { SinkOverride = node }, ct)).IsSuccess.ShouldBeTrue();
        var id = Guid.CreateVersion7();
        var item = Item("any", 1);
        item.Id = Google.Protobuf.ByteString.CopyFrom(id.ToByteArray(bigEndian: true));

        connector.OnObservation(item);
        connector.OnObservation(item);
        connector.OnObservation(Item("any", 2));
        var wrong = Item("any", 3);
        wrong.Id = Google.Protobuf.ByteString.CopyFrom(new byte[15]);
        connector.OnObservation(wrong);

        node.Ids.Count.ShouldBe(2, "without an id, or with one of a wrong length, the sink gives its own");
        node.Ids.Distinct().Count().ShouldBe(1, "a resend: the event log drops the second");
        inner.Sink.Properties.Count.ShouldBe(4, "no report is lost for its id");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-4, true)]
    [InlineData(4, true)]
    [InlineData(-6, false)]
    [InlineData(6, false)]
    [InlineData(-60 * 24 * 365 * 50, false)]
    [InlineData(60 * 24 * 365 * 50, false)]
    public async Task IHO_U_057_An_id_whose_time_is_far_from_the_nodes_clock_is_not_used_and_the_report_kept(int minutes, bool used)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await HostHarness.StartAsync(_ => new ProbeConnector());
        await using var connector = harness.Connector();
        using var inner = HostHarness.Context();
        var node = new HoldingSink(inner.Sink, new DeviceKey("srv", "new"));
        (await connector.InitializeAsync(new CountingContext(inner) { SinkOverride = node }, ct)).IsSuccess.ShouldBeTrue();
        var item = Item("any", 1);
        item.Id = Google.Protobuf.ByteString.CopyFrom(Guid.CreateVersion7(harness.Time.GetUtcNow().AddMinutes(minutes)).ToByteArray(bigEndian: true));

        connector.OnObservation(item);

        node.Ids.Count.ShouldBe(used ? 1 : 0, "the event journal finds an event by the time in its id");
        inner.Sink.Properties.Count.ShouldBe(1);
        RemoteConnector.IsUsableId(Enumerable.Repeat((byte)0xFF, 16).ToArray(), harness.Time.GetUtcNow()).ShouldBeFalse();
    }

    [Fact]
    public async Task IHO_U_091_The_key_of_an_event_comes_through_the_link_and_a_host_that_sends_none_is_taken_as_before()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        using var node = HostHarness.Context();
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();
        var host = await probe.Initialized.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var at = DateTimeOffset.UnixEpoch.AddDays(20_000);
        Dictionary<string, WpValue> payload = new() { ["n"] = WpValue.Int(1) };

        host.Sink.ReportKeyedEvent(_door, "p.keyed", "42", at, payload);
        host.Sink.ReportEvent(_door, "p.plain", payload, at);
        await host.Sink.FlushAsync(ct);

        var events = node.Sink.Events;
        events.Select(e => (e.EventPath, e.Key)).ShouldBe([("p.keyed", "42"), ("p.plain", null)]);
        events.ShouldAllBe(e => e.SourceTime == at && e.Payload!["n"].AsInt() == 1);
    }

    [Fact]
    public async Task IHO_U_056_Two_hosts_that_send_the_same_id_suppress_nothing_of_each_other()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await HostHarness.StartAsync(_ => new ProbeConnector());
        var id = Guid.CreateVersion7();
        var item = Item("any", 1);
        item.Id = Google.Protobuf.ByteString.CopyFrom(id.ToByteArray(bigEndian: true));
        List<Guid> ids = [];

        // Two connections on one host, one of them also on another host (its package runs in a host of its own).
        var connection = Guid.NewGuid();
        foreach (var spec in new[] { HostHarness.Spec(connection), HostHarness.Spec(), HostHarness.Spec(connection, package: "vendor.other") })
        {
            await using var connector = harness.Connector(spec);
            using var inner = HostHarness.Context();
            var node = new HoldingSink(inner.Sink, new DeviceKey("srv", "new"));
            (await connector.InitializeAsync(new CountingContext(inner) { SinkOverride = node }, ct)).IsSuccess.ShouldBeTrue();
            connector.OnObservation(item);
            inner.Sink.Properties.Count.ShouldBe(1);
            ids.Add(node.Ids.ShouldHaveSingleItem());
        }

        harness.Sessions.Count.ShouldBe(2);
        ids.Distinct().Count().ShouldBe(3, "the event log keeps all three records");
        ids.ShouldNotContain(id);
        ids.ShouldAllBe(i => i.Version == 7);
    }

    [Fact]
    public async Task IHO_U_053_Hosts_and_nodes_of_before_held_items_work_as_they_did()
    {
        // An older node names no held item: the flush completes with the ack, as it always did.
        List<ObservationBatch> sent = [];
        var batcher = new ObservationBatcher(m => sent.Add(m.Observations), maxBatchItems: 2, maxBuffered: 100);
        batcher.Enqueue(Item("a", 1));
        var flush = batcher.FlushAsync("a", [_door], CancellationToken.None).AsTask();
        batcher.OnAck(Ack(1, "a", accepted: 1));
        (await flush.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Accepted.ShouldBe(1);

        // Settled items of a batch this host does not know (an earlier session, sent twice), or beyond the batch: ignored.
        batcher.OnSettled(new ObservationSettled { Batch = 77, Items = { 0, 1 } });
        batcher.Enqueue(Item("a", 2));
        batcher.OnAck(new ObservationAck { Batch = 2, Held = { 9 } });
        await batcher.FlushAsync("a", [_door], CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // An older host sees an ack it understands and an unknown message without a body, which it ignores (its default case).
        var ack = new ObservationAck { Batch = 3, Held = { 0 } };
        ack.Held.Clear();
        ack.ShouldBe(new ObservationAck { Batch = 3 }, "the held items are an added field: nothing else changes for it");
        ObservationAck.Descriptor.FindFieldByName("held").FieldNumber.ShouldBe(3);
        NodeToHost.Descriptor.FindFieldByName("settled").FieldNumber.ShouldBe(19);
        NodeHostSession.MaxProtocol.ShouldBe(1u, "no new protocol version: both sides still accept each other");
    }

    [Fact]
    public async Task IHO_U_006_Stop_reply_follows_the_observations_reported_before_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector { OnStop = c => c.Sink.ReportProperty(_door, "p.value", WpValue.String("last")) };
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        using var node = HostHarness.Context();
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();

        await connector.StartAsync(ct);
        await connector.StopAsync(ct);

        node.Sink.Properties.Single().Value.ShouldBe(WpValue.String("last"));
    }

    private static Func<HostLaunch, CancellationToken, Task<int>> FakeHost(TaskCompletionSource<HostLaunch> launched) => async (launch, ct) =>
    {
        launched.TrySetResult(launch);
        await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
        return 0;
    };

    private static Observation Item(string instance, long value) =>
        new() { InstanceId = instance, Property = new PropertyReport { Device = _door.ToProto(), Path = "p.value", Value = WpValue.Int(value).ToProto() } };

    private static ObservationAck Ack(ulong batch, string instance, int accepted, int unknown = 0) =>
        new() { Batch = batch, Counts = { new SinkCounts { InstanceId = instance, Accepted = accepted, UnknownDevices = unknown } } };

    private static DeviceHandle Handle(string id, long floor = 1) =>
        new(new DeviceKey("srv", id), "vendor.test.door", "1.0.0", new Dictionary<string, WpValue> { ["floor"] = WpValue.Int(floor) }, []);

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(until, "condition not met in time");
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
        }
    }
}
