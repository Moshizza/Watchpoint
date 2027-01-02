using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Net;
using ConnectorStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;

namespace Watchpoint.Integrations.Tests;

/// <summary>The connector context (spec IRT §8, IRT-U-048…058).</summary>
[Trait("layer", "U")]
[Trait("spec", "IRT")]
public sealed class ConnectorContextTests
{
    private static readonly DeviceKey _d1 = new("root", "d1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_048_Sink_maps_keys_and_counts_unknown_devices()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        var device = h.Registry.AddDevice(server, "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var connector = h.Host.Created.Single();
        var sink = connector.Context.Sink;
        var command = Guid.CreateVersion7();

        // Past the connect-time race (IRT-U-067…069): the first reconcile's map rebuild has completed.
        await Eventually.UntilAsync(() => ((DeviceMap)connector.Context.Devices).Ready, because: "the map is rebuilt after the first reconcile", ct: Ct);

        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("open"), sourceTime: h.Clock.GetUtcNow(), causedByCommand: command);
        sink.ReportEvent(_d1, "doorPosition.forced");
        sink.ReportServerHealth("root", Connectivity.Online);
        sink.ReportProperty(new DeviceKey("root", "unknown"), "doorPosition.position", WpValue.Enum("open"));
        sink.ReportServerProperty("other", "health.status", WpValue.Enum("ok"));
        var flushed = await sink.FlushAsync(Ct);

        flushed.ShouldBe(new SinkFlushResult(3, 0, 0), "known devices are accepted at once; the unknown ones are held (IRT-U-070)");
        h.Manager.GetStatus(id).Counters.UnknownDevices.ShouldBe(0);
        var observations = h.Ingest.All;
        observations.Count.ShouldBe(3);
        observations.ShouldAllBe(o => o.Connection == id && o.Id != Guid.Empty);
        observations[0].ShouldSatisfyAllConditions(
            o => o.Kind.ShouldBe(ObservationKind.Property),
            o => o.Device.ShouldBe(device.Id),
            o => o.Property.ShouldBe(PropertyPath.Parse("doorPosition.position").Value),
            o => o.CorrelatedCommand.ShouldBe(CommandId.From(command)));
        observations[1].Event!.Value.Value.ShouldBe("doorPosition.forced");
        observations[2].Server.ShouldBe(server.Id);

        // Nothing imported them in time: unknown.
        await h.AdvanceAsync(h.Options.UnknownDeviceHold);
        h.Manager.GetStatus(id).Counters.UnknownDevices.ShouldBe(2);

        // Unknown devices are logged at most once a minute, with the count.
        await h.AdvanceAsync(TimeSpan.FromMinutes(1));
        sink.ReportProperty(new DeviceKey("root", "unknown"), "doorPosition.position", WpValue.Enum("open"));
        ((long)h.Logs.WithEventId(1840).ShouldHaveSingleItem().Properties["Count"]!).ShouldBe(3);
    }

    [Fact]
    public async Task IRT_U_049_Sink_auto_flush_cadence()
    {
        await using var h = new ConnectionHarness();
        await using var sink = Sink(h, out _);

        for (var i = 0; i < 600; i++)
        {
            sink.ReportProperty(_d1, "doorPosition.position", WpValue.Int(i));
        }

        await Eventually.UntilAsync(() => h.Ingest.Calls == 1, because: "500 items flush at once", ct: Ct);
        h.Ingest.Batches[0].Count.ShouldBe(500);
        await Eventually.UntilAsync(() => sink.Buffered == 100, because: "the rest waits", ct: Ct);
        h.Ingest.Calls.ShouldBe(1, "no flush before 50 ms");

        // In steps: the sender may have worked out how long to wait, and not wait yet. A single step would be lost then.
        var sent = h.Clock.GetUtcNow();
        await h.AdvanceUntilAsync(() => h.Ingest.Calls == 2, TimeSpan.FromMilliseconds(10), "the remaining 100");
        ObservationSink.FlushInterval.ShouldBe(TimeSpan.FromMilliseconds(50));
        (h.Clock.GetUtcNow() - sent).ShouldBeGreaterThanOrEqualTo(ObservationSink.FlushInterval);
        h.Ingest.Batches[1].Count.ShouldBe(100);
        h.Ingest.All.Select(o => o.Value).ShouldBe([.. Enumerable.Range(0, 600).Select(i => WpValue.Int(i))], "in order");
    }

    [Fact]
    public async Task IRT_U_050_FlushAsync_waits_for_prior_items_only()
    {
        await using var h = new ConnectionHarness();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        h.Ingest.Hold = call => call == 1 ? first.Task : second.Task;
        await using var sink = Sink(h, out _);

        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Int(1));
        var flushA = sink.FlushAsync(Ct).AsTask();
        await Eventually.UntilAsync(() => h.Ingest.Calls == 1, because: "A is sent", ct: Ct);
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Int(2));
        flushA.IsCompleted.ShouldBeFalse("A is not durable yet");

        first.SetResult();
        (await flushA.WaitAsync(TestTimeouts.Default, Ct)).Accepted.ShouldBe(1);

        // B goes with the next automatic flush (50 ms).
        await h.AdvanceUntilAsync(() => h.Ingest.Calls == 2, TimeSpan.FromMilliseconds(10), "B is sent");
        var flushB = sink.FlushAsync(Ct).AsTask();
        flushB.IsCompleted.ShouldBeFalse("B is still in the ingest");
        second.SetResult();
        (await flushB.WaitAsync(TestTimeouts.Default, Ct)).Accepted.ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_051_Sink_never_blocks_Report_when_full()
    {
        await using var h = new ConnectionHarness();
        h.Ingest.Gate = new TaskCompletionSource();
        await using var sink = Sink(h, out _);
        var paths = Enumerable.Range(0, 1000).Select(i => "doorPosition.p" + i).ToArray();

        // 120,000 reports with the ingest stalled: buffer 50,000 + overflow 50,000, then coalescing.
        for (var i = 0; i < 110_000; i++)
        {
            sink.ReportProperty(_d1, paths[i % paths.Length], WpValue.Int(i));
        }

        for (var i = 0; i < 10_000; i++)
        {
            sink.ReportEvent(_d1, "doorPosition.forced", new Dictionary<string, WpValue> { ["n"] = WpValue.Int(i) });
        }

        sink.Buffered.ShouldBe(100_000 + paths.Length + 10_000, "properties beyond the overflow coalesce per path, events are kept");
        var flush = sink.FlushAsync(Ct).AsTask();
        flush.IsCompleted.ShouldBeFalse("FlushAsync waits while the ingest is stalled");

        h.Ingest.Gate.SetResult();
        await flush.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var all = h.Ingest.All;
        all.Count.ShouldBe(111_000);
        all.Count(o => o.Kind == ObservationKind.Event).ShouldBe(10_000);
        all.Where(o => o.Kind == ObservationKind.Event).Select(o => o.Payload!["n"]).ShouldBe([.. Enumerable.Range(0, 10_000).Select(i => WpValue.Int(i))]);
        all.Last(o => o.Property?.Value == "doorPosition.p0").Value.ShouldBe(WpValue.Int(109_000), "the latest value per path");
    }

    [Fact]
    public async Task IRT_U_052_Store_limits()
    {
        var repository = new InMemoryConnectionRepository();
        var id = ConnectionId.New();
        await using var h = new ConnectionHarness();
        using var store = new ConnectionStore(id, repository, h.Logger);

        var tooBig = await Should.ThrowAsync<ConnectionStoreLimitException>(store.SetAsync("big", new byte[(64 * 1024) + 1], Ct).AsTask());
        tooBig.Error.Code.Value.ShouldBe(IntegrationErrors.StoreLimit);

        // Concurrent writers: serialised, every value durable, the total limit holds.
        await Task.WhenAll(Enumerable.Range(0, 15).Select(i => store.SetAsync("k" + i, new byte[64 * 1024], Ct).AsTask()));
        var total = await Should.ThrowAsync<ConnectionStoreLimitException>(store.SetAsync("k15", new byte[64 * 1024], Ct).AsTask());
        total.Error.Args["limit"].ShouldBe("total");
        await store.SetAsync("k0", new byte[1000], Ct);
        await store.DeleteAsync("k1", Ct);
        await store.SetAsync("k15", new byte[1000], Ct);

        var persisted = await repository.LoadAsync(id, Ct);
        persisted.Keys.Order().ShouldBe(Enumerable.Range(0, 16).Where(i => i != 1).Select(i => "k" + i).Order());
        using var reopened = new ConnectionStore(id, repository, h.Logger);
        foreach (var (key, value) in persisted)
        {
            (await reopened.GetAsync(key, Ct))!.Length.ShouldBe(value.Length);
            (await store.GetAsync(key, Ct))!.Length.ShouldBe(value.Length);
        }

        (await store.GetAsync("big", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task IRT_U_152_A_store_value_is_replaced_only_while_it_is_one_the_writer_knows()
    {
        var repository = new InMemoryConnectionRepository();
        var id = ConnectionId.New();
        await using var h = new ConnectionHarness();
        using var store = new ConnectionStore(id, repository, h.Logger);
        static byte[] Hash(byte value) => System.Security.Cryptography.SHA256.HashData([value]);

        // An empty hash stands for no entry.
        (await store.ReplaceAsync("cursor", new byte[] { 1 }, [Hash(9)], Ct)).ShouldBeFalse();
        (await store.ReplaceAsync("cursor", new byte[] { 1 }, [[]], Ct)).ShouldBeTrue();
        (await store.GetAsync("cursor", Ct)).ShouldBe([1]);

        // Another node wrote: this one remembers 1, the database has 5.
        await repository.SetAsync(id, "cursor", [5], Ct);
        (await store.ReplaceAsync("cursor", new byte[] { 2 }, [Hash(1)], Ct)).ShouldBeFalse();
        (await store.GetAsync("cursor", Ct)).ShouldBe([5]);
        (await store.ReplaceAsync("cursor", new byte[] { 6 }, [Hash(1), Hash(5)], Ct)).ShouldBeTrue();
        (await repository.LoadAsync(id, Ct))["cursor"].ShouldBe([6]);
        (await store.ReplaceAsync("cursor", null, [Hash(6)], Ct)).ShouldBeTrue();
        (await store.GetAsync("cursor", Ct)).ShouldBeNull();

        var tooBig = await Should.ThrowAsync<ConnectionStoreLimitException>(store.ReplaceAsync("cursor", new byte[(64 * 1024) + 1], [[]], Ct).AsTask());
        tooBig.Error.Code.Value.ShouldBe(IntegrationErrors.StoreLimit);
    }

    [Fact]
    public async Task IRT_U_053_Scheduler_paused_when_disconnected()
    {
        await using var h = new ConnectionHarness();
        h.Host.Configure = c => c.OnStart = (connector, _) =>
        {
            connector.Context.Scheduler.SchedulePolling("poll", TimeSpan.FromSeconds(1), _ => ValueTask.CompletedTask);
            connector.Context.Scheduler.SchedulePolling("always", TimeSpan.FromSeconds(1), _ => ValueTask.CompletedTask, new PollingOptions(RunWhenDisconnected: true));
            return ValueTask.CompletedTask;
        };
        var id = await h.StartedAsync(ConnectionState.Starting);
        await Eventually.UntilAsync(() => h.Manager.Runtime(id)!.Current?.Services?.Scheduler.Count == 2, because: "the loops are scheduled", ct: Ct);
        var scheduler = h.Manager.Runtime(id)!.Current!.Services!.Scheduler;
        var connector = h.Host.Created.Single();
        scheduler.IsPaused("poll").ShouldBeTrue("not connected yet");
        scheduler.IsPaused("always").ShouldBeFalse();

        connector.Context.Health.Report(ConnectorStatus.Connected);
        await h.WaitForAsync(id, ConnectionState.Connected);
        scheduler.IsPaused("poll").ShouldBeFalse();

        connector.Context.Health.Report(ConnectorStatus.Disconnected);
        await h.WaitForAsync(id, ConnectionState.Reconnecting);
        scheduler.IsPaused("poll").ShouldBeTrue();
        scheduler.IsPaused("always").ShouldBeFalse();

        (await h.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        scheduler.Count.ShouldBe(0, "registrations are disposed at stop");
    }

    [Fact]
    public async Task IRT_U_093_A_connection_shown_as_connected_accepts_a_reconciliation()
    {
        await using var h = new ConnectionHarness();
        h.Host.Configure = c => c.OnStart = (_, _) => ValueTask.CompletedTask;
        var id = await h.StartedAsync(ConnectionState.Starting);
        var runtime = h.Manager.Runtime(id)!;
        await h.SettledAsync(); // started, not connected yet

        // The transition reads the counters right after it published the status: hold it there.
        bool accepts;
        lock (runtime.Counters.SnapshotLock)
        {
            h.Host.Created.Single().Context.Health.Report(ConnectorStatus.Connected);
            SpinWait.SpinUntil(() => runtime.Status.State == ConnectionState.Connected, TestTimeouts.Default).ShouldBeTrue("connected");
            accepts = runtime.Running is not null;
        }

        accepts.ShouldBeTrue("whoever sees Connected can call the connector");
        (await h.Manager.DescribeAndReconcileAsync(id, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task IRT_U_054_Gate_priority_and_concurrency()
    {
        await using var h = new ConnectionHarness();
        var defaults = await h.StartedAsync(name: "Default");
        h.Host.Created.Single().Context.Gate.MaxConcurrency.ShouldBe(ConnectorContextFactory.DefaultMaxConcurrency);
        var created = await h.Manager.CreateAsync(h.NewConnection("One", """{ "host": "a", "maxConcurrency": 1 }"""), ConnectionHarness.Ctx, Ct);
        await h.WaitForAsync(created.Value, ConnectionState.Connected);
        var gate = h.Host.Created.Single(c => c.Context.Connection.Id == created.Value.Value).Context.Gate;
        gate.MaxConcurrency.ShouldBe(1);

        var busy = new TaskCompletionSource();
        var order = new List<CommandPriority>();
        var running = gate.RunAsync(CommandPriority.Normal, async _ => await busy.Task.ContinueWith(_ => 0, TaskScheduler.Default), Ct).AsTask();
        var queued = new[] { CommandPriority.Background, CommandPriority.Normal, CommandPriority.High, CommandPriority.Critical }
            .Select(p => gate.RunAsync(p, _ =>
            {
                lock (order)
                {
                    order.Add(p);
                }

                return ValueTask.FromResult(0);
            }, Ct).AsTask()).ToList();
        order.ShouldBeEmpty("one at a time");

        busy.SetResult();
        await Task.WhenAll([running, .. queued]).WaitAsync(TestTimeouts.Default, Ct);
        order.ShouldBe([CommandPriority.Critical, CommandPriority.High, CommandPriority.Normal, CommandPriority.Background]);
        h.Manager.GetStatus(defaults).State.ShouldBe(ConnectionState.Connected);
    }

    [Fact]
    public async Task IRT_U_055_Secret_accessor_uses_vault_with_owner_and_purpose()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        var context = h.Host.Created.Single().Context;

        using (var secret = await context.Secrets.GetAsync("password", Ct))
        {
            secret.ShouldNotBeNull().UseAsString(s => s).ShouldBe("S3cret-value!");
            secret.ToString().ShouldBe("***");

            // A connector that logs the value: masked by the runtime's loggers.
            var logger = context.Logging.CreateLogger("Vendor.Acme");
            secret.UseAsString(s =>
            {
#pragma warning disable CA1848 // A connector's own logging call, as connectors write it.
                logger.LogWarning("login with password={Password} -> {Raw}", s, s);
#pragma warning restore CA1848
                return 0;
            });
        }

        (await context.Secrets.GetAsync("token", Ct)).ShouldBeNull("not set");
        var read = h.Vault.Calls.Where(c => c.Action == "read").ShouldHaveSingleItem();
        read.Owner.ShouldBe(new Secrets.Contracts.SecretOwner("Integrations", id.Value));
        read.Purpose.ShouldBe("connector");
        var logged = h.Logs.Entries.Single(e => e.Category == "Watchpoint.Connector.vendor.acme");
        logged.RenderedMessage.ShouldBe("login with password=*** -> ***");
        h.Logs.Entries.ShouldAllBe(e => !e.RenderedMessage.Contains("S3cret-value!") && !e.Properties.Values.Any(v => Equals(v, "S3cret-value!")));
    }

    [Fact]
    public async Task IRT_U_056_SecureHttp_pin_CA_system_trust_and_plain_HTTP_rules()
    {
        var https = new Uri("https://vendor.example/");
        var http = new Uri("http://vendor.example/");
        var strict = new ConnectorHttp(allowInsecureHttp: false);
        var relaxed = new ConnectorHttp(allowInsecureHttp: true);

        using (var system = strict.CreateClient(new HttpClientOptions(https, TimeSpan.FromSeconds(5))))
        {
            system.BaseAddress.ShouldBe(https);
        }

        using (var pinned = strict.CreateClient(new HttpClientOptions(https, TimeSpan.FromSeconds(5), PinnedPublicKeySha256: Convert.ToHexString(SHA256.HashData([1, 2, 3])))))
        {
            pinned.Timeout.ShouldBe(TimeSpan.FromSeconds(5));
        }

        using var key = RSA.Create(2048);
        using var ca = new CertificateRequest("CN=Vendor CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        using (var custom = strict.CreateClient(new HttpClientOptions(https, TimeSpan.FromSeconds(5), CustomCaPem: ca.ExportCertificatePem())))
        {
            custom.BaseAddress.ShouldBe(https);
        }

        Should.Throw<ArgumentException>(() => strict.CreateClient(new HttpClientOptions(https, TimeSpan.FromSeconds(5), PinnedPublicKeySha256: "not-a-pin")));

        // Plain HTTP: only when the connector asks AND the connection settings allow it.
        Should.Throw<InvalidOperationException>(() => strict.CreateClient(new HttpClientOptions(http, TimeSpan.FromSeconds(5), AllowHttp: true)));
        Should.Throw<InvalidOperationException>(() => relaxed.CreateClient(new HttpClientOptions(http, TimeSpan.FromSeconds(5))));
        using (var plain = relaxed.CreateClient(new HttpClientOptions(http, TimeSpan.FromSeconds(5), AllowHttp: true)))
        {
            plain.BaseAddress.ShouldBe(http);
        }

        await using var h = new ConnectionHarness();
        var created = await h.Manager.CreateAsync(h.NewConnection(settings: """{ "host": "a", "allowInsecureHttp": true }"""), ConnectionHarness.Ctx, Ct);
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(created.Value, ConnectionState.Connected);
        h.Host.Created.Single().Context.Http.ShouldBeOfType<ConnectorHttp>().AllowInsecureHttp.ShouldBeTrue();
        h.Logs.WithEventId(1826).ShouldHaveSingleItem("a warning on start");
    }

    [Fact]
    public async Task IRT_U_057_Inbound_HTTP_auth_enforced_before_handler()
    {
        await using var h = new ConnectionHarness();
        var created = await h.Manager.CreateAsync(h.NewConnection(secrets: new Dictionary<string, string> { ["password"] = "p-1234", ["token"] = "hook-secret" }),
            ConnectionHarness.Ctx, Ct);
        var id = created.Value;
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var inbound = h.Host.Created.Single().Context.Inbound;
        var calls = 0;
        ValueTask<InboundResponse> Handler(InboundRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            request.Body.Length.ShouldBe(5);
            return ValueTask.FromResult(new InboundResponse(202, "done"u8.ToArray(), "text/plain"));
        }

        var shared = await inbound.RegisterHttpAsync("/hook/", new InboundAuth.SharedSecretHeader("X-Token", "token"), Handler, Ct);
        shared.Address.ShouldBe($"/integrations/{id.Value:D}/hook");
        await inbound.RegisterHttpAsync("signed", new InboundAuth.HmacSignature("X-Signature", "token", "HMACSHA256"), Handler, Ct);
        Should.Throw<ArgumentException>(() => inbound.RegisterHttpAsync("x", new InboundAuth.SharedSecretHeader("X", "undeclared"), Handler, Ct).AsTask());

        (await SendAsync(h, id, "hook")).ShouldBe(401);
        (await SendAsync(h, id, "hook", ("X-Token", "wrong"))).ShouldBe(401);
        calls.ShouldBe(0, "the handler never runs for a refused request");
        (await SendAsync(h, id, "hook", ("X-Token", "hook-secret"))).ShouldBe(202);
        var signature = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData("hook-secret"u8, "hello"u8));
        (await SendAsync(h, id, "signed", ("X-Signature", signature))).ShouldBe(202);
        (await SendAsync(h, id, "signed", ("X-Signature", "sha256=" + new string('0', 64)))).ShouldBe(401);
        (await SendAsync(h, id, "missing", ("X-Token", "hook-secret"))).ShouldBe(404);
        (await SendAsync(h, id, "hook", new byte[InboundRouter.MaxBodyBytes + 1], ("X-Token", "hook-secret"))).ShouldBe(413);
        calls.ShouldBe(2);
        h.Logs.WithEventId(1846).Count().ShouldBe(3);

        // Released when the connector stops.
        (await h.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        h.Router.Count.ShouldBe(0);
        (await SendAsync(h, id, "hook", ("X-Token", "hook-secret"))).ShouldBe(404);
    }

    [Fact]
    public async Task IRT_U_058_Inbound_TCP_requires_manifest_permission_and_setting()
    {
        await using var h = new ConnectionHarness();
        var secrets = new SecretAccessor(ConnectionId.New(), new Dictionary<string, SecretId>(), h.Vault, new SecretRedaction([]), h.Logger);
        var received = new TaskCompletionSource<string>();
        async ValueTask Handler(Stream stream, CancellationToken ct)
        {
            var buffer = new byte[5];
            await stream.ReadExactlyAsync(buffer, ct);
            received.TrySetResult(Encoding.ASCII.GetString(buffer));
        }

        Endpoints(permitted: false, enabled: true).ShouldSatisfyAllConditions(
            e => Should.Throw<UnauthorizedAccessException>(() => e.RegisterTcpAsync(0, IPAddress.Loopback, Handler, Ct).AsTask()));
        Endpoints(permitted: true, enabled: false).ShouldSatisfyAllConditions(
            e => Should.Throw<UnauthorizedAccessException>(() => e.RegisterTcpAsync(0, IPAddress.Loopback, Handler, Ct).AsTask()));

        await using var allowed = Endpoints(permitted: true, enabled: true);
        var registration = await allowed.RegisterTcpAsync(0, IPAddress.Loopback, Handler, Ct);
        var port = int.Parse(registration.Address[(registration.Address.LastIndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port, Ct);
            await client.GetStream().WriteAsync("hello"u8.ToArray(), Ct);
            (await received.Task.WaitAsync(TestTimeouts.Default, Ct)).ShouldBe("hello");
        }

        await registration.DisposeAsync();
        using var refused = new TcpClient();
        await Should.ThrowAsync<SocketException>(refused.ConnectAsync(IPAddress.Loopback, port, Ct).AsTask());

        InboundEndpoints Endpoints(bool permitted, bool enabled) =>
            new(ConnectionId.New(), h.Router, secrets, new HashSet<string>(), permitted, enabled, h.Logger);
    }

    [Fact]
    public async Task IRT_U_084_Inbound_TCP_caps_the_open_connections_of_a_listener()
    {
        await using var h = new ConnectionHarness();
        var secrets = new SecretAccessor(ConnectionId.New(), new Dictionary<string, SecretId>(), h.Vault, new SecretRedaction([]), h.Logger);
        var refused = 0L;
        await using var endpoints = new InboundEndpoints(ConnectionId.New(), h.Router, secrets, new HashSet<string>(), true, true, h.Logger,
            tcpRefused: count => Volatile.Write(ref refused, count));
        var registration = await endpoints.RegisterTcpAsync(0, IPAddress.Loopback, async (stream, ct) =>
        {
            await stream.WriteAsync("+"u8.ToArray(), ct);
            _ = await stream.ReadAsync(new byte[1], ct); // open until the peer closes
        }, Ct);
        var port = int.Parse(registration.Address[(registration.Address.LastIndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);

        var clients = new List<TcpClient>();
        try
        {
            for (var i = 0; i < InboundTcpLimit.MaxConnections; i++)
            {
                (await ServedAsync()).ShouldBeTrue();
            }

            (await ServedAsync()).ShouldBeFalse();
            (await ServedAsync()).ShouldBeFalse();
            // The listener closes a refused client before it counts and logs it: the client can see the end first.
            await Eventually.UntilAsync(() => Volatile.Read(ref refused) == 2, TestTimeouts.Default, "both refusals are counted", ct: Ct);
            h.Logs.WithEventId(1854).ShouldHaveSingleItem();

            // A place is free again once a connection ends; the listener went on.
            clients[0].Dispose();
            await Eventually.UntilAsync(async () => await ServedAsync(), TestTimeouts.Default, "a place is free", ct: Ct);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }

        async Task<bool> ServedAsync()
        {
            var client = new TcpClient();
            clients.Add(client);
            await client.ConnectAsync(IPAddress.Loopback, port, Ct);
            try
            {
                return await client.GetStream().ReadAsync(new byte[1], Ct).AsTask().WaitAsync(TestTimeouts.Default, Ct) == 1;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    [Fact]
    public async Task IRT_U_194_The_device_map_names_the_devices_that_are_switched_off()
    {
        await using var h = new ConnectionHarness();
        var id = ConnectionId.New();
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "on");
        var map = new DeviceMap(h.Logger, id.Value);
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        map.Disabled.ShouldBeEmpty();
        var changes = 0;
        map.Changed += (_, _) => changes++;

        // Imported and off from the beginning: the connector never had it, and has to know all the same.
        h.Registry.AddDevice(server, "off", enabled: false);
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));

        changes.ShouldBe(1);
        map.Disabled.ShouldHaveSingleItem().ShouldBe(new DeviceKey("root", "off"));
        map.All.Select(d => d.Key.NativeId).ShouldBe(["on"]);
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        changes.ShouldBe(1, "nothing changed");
    }

    private static ObservationSink Sink(ConnectionHarness h, out ConnectionCounterSource counters)
    {
        var id = ConnectionId.New();
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "d1");
        var map = new DeviceMap(h.Logger, id.Value);
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        map.MarkRebuilt(); // a fully set-up map, not the pre-connect race window IRT_U_067…069 exercise.
        counters = new ConnectionCounterSource();
        return new ObservationSink(id, h.Ingest, map, counters, _ => { }, h.Options.SinkBuffer, h.Options.UnknownDeviceHold, h.Clock, h.Logger);
    }

    /// <summary>
    /// A sink whose map starts empty, like a freshly launched instance before its first connect: the eager, pre-connect
    /// preload (<see cref="ConnectorContextFactory.Create"/>) finds nothing to load and does not mark the map ready.
    /// </summary>
    private static (ObservationSink Sink, DeviceMap Map, ConnectionCounterSource Counters) SinkWithEmptyMap(ConnectionHarness h, out ConnectionId id)
    {
        id = ConnectionId.New();
        var map = new DeviceMap(h.Logger, id.Value);
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        var counters = new ConnectionCounterSource();
        var sink = new ObservationSink(id, h.Ingest, map, counters, _ => { }, h.Options.SinkBuffer, h.Options.UnknownDeviceHold, h.Clock, h.Logger);
        return (sink, map, counters);
    }

    private static Task<int> SendAsync(ConnectionHarness h, ConnectionId id, string path, params (string Name, string Value)[] headers) =>
        SendAsync(h, id, path, "hello"u8.ToArray(), headers);

    private static async Task<int> SendAsync(ConnectionHarness h, ConnectionId id, string path, byte[] body, params (string Name, string Value)[] headers)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = new MemoryStream(body);
        http.Request.ContentLength = body.Length;
        http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        http.Response.Body = new MemoryStream();
        foreach (var (name, value) in headers)
        {
            http.Request.Headers[name] = value;
        }

        await h.Router.HandleAsync(http, id.Value, path);
        return http.Response.StatusCode;
    }

    [Fact]
    public async Task IRT_U_064_Inbound_TCP_is_granted_by_the_manifest_permissions_and_by_nothing_else()
    {
        await using var h = new ConnectionHarness();
        var secrets = new SecretAccessor(ConnectionId.New(), new Dictionary<string, SecretId>(), h.Vault, new SecretRedaction([]), h.Logger);
        ValueTask Handler(Stream stream, CancellationToken ct) => ValueTask.CompletedTask;
        string Manifest(string permissions) => """
            {"$schema":"https://schemas.watchpoint.dev/manifest/1.json","id":"acme.integration.demo","version":"1.0.0","vendor":"Acme","category":"generic","contract":"^1.0",
             "minWatchpointVersion":"1.0.0","platforms":["linux-x64"],"nativeCode":false,"isolation":"inProcessAllowed","licence":{"class":"included"},__PERMISSIONS__
             "connectors":[{"class":"A::A.C","serverType":"demo.server","supportedVendorVersions":"*","features":["discovery"],"settingsSchema":{"type":"object","properties":{}},"secretsSchema":{"fields":[]}}],
             "types":[],"capabilities":[],"ruleTemplates":[],"files":[{"path":"lib/A.dll","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}
            """.Replace("__PERMISSIONS__", permissions, StringComparison.Ordinal);
        var reader = new DocumentReader(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../schemas")));
        ManifestDocument Read(string permissions) => reader.ReadManifest(Encoding.UTF8.GetBytes(Manifest(permissions)), "manifest.json").Value;
        InboundEndpoints Endpoints(ManifestDocument manifest, bool enabled) =>
            new(ConnectionId.New(), h.Router, secrets, new HashSet<string>(), InProcessHost.PermissionsOf(manifest).Contains(InboundEndpoints.InboundTcpPermission), enabled, h.Logger);

        // No permissions in the manifest: nothing granted, even when the connection enables TCP. UDP alone does not grant TCP.
        InProcessHost.PermissionsOf(Read(string.Empty)).ShouldBeEmpty();
        InProcessHost.PermissionsOf(Read("\"permissions\":[\"inboundUdp\"],")).ShouldBe(["inboundUdp"]);
        Should.Throw<UnauthorizedAccessException>(() => Endpoints(Read(string.Empty), enabled: true).RegisterTcpAsync(0, IPAddress.Loopback, Handler, Ct).AsTask());
        Should.Throw<UnauthorizedAccessException>(() => Endpoints(Read("\"permissions\":[\"inboundUdp\"],"), enabled: true).RegisterTcpAsync(0, IPAddress.Loopback, Handler, Ct).AsTask());

        // Declared in the manifest and enabled in the connection settings: allowed; declared but not enabled: refused.
        var tcp = Read("\"permissions\":[\"inboundTcp\",\"inboundUdp\"],");
        InProcessHost.PermissionsOf(tcp).ShouldBe(["inboundTcp", "inboundUdp"], ignoreOrder: true);
        Should.Throw<UnauthorizedAccessException>(() => Endpoints(tcp, enabled: false).RegisterTcpAsync(0, IPAddress.Loopback, Handler, Ct).AsTask());
        await using var allowed = Endpoints(tcp, enabled: true);
        var registration = await allowed.RegisterTcpAsync(0, IPAddress.Loopback, Handler, Ct);
        registration.Address.ShouldContain(IPAddress.Loopback.ToString());
    }

    [Fact]
    public async Task IRT_U_092_A_source_time_that_goes_back_is_counted_and_logged_once_an_hour_and_the_value_kept()
    {
        await using var h = new ConnectionHarness();
        await using var sink = Sink(h, out var counters);
        var now = h.Clock.GetUtcNow();

        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("open"), sourceTime: now);
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("closed"), sourceTime: now);
        sink.ReportProperty(_d1, "lockable.lockState", WpValue.Enum("locked"), sourceTime: now.AddMinutes(-5));
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("ajar"));
        counters.Snapshot().SourceTimesBack.ShouldBe(0, "the same time, another property, or no time is no step back");

        // The clock of the source is set back: the value is a real change and goes on, the next one is measured against it.
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("open"), sourceTime: now.AddSeconds(-30));
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("closed"), sourceTime: now.AddSeconds(-20));
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("open"), sourceTime: now.AddSeconds(-25));
        await sink.FlushAsync(Ct);

        h.Ingest.All.Count.ShouldBe(7, "every value goes to the ingest, the last to arrive wins");
        counters.Snapshot().SourceTimesBack.ShouldBe(2);
        h.Logs.WithEventId(1899).Count().ShouldBe(1);

        await h.AdvanceAsync(TimeSpan.FromHours(1));
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("closed"), sourceTime: now.AddSeconds(-40));

        counters.Snapshot().SourceTimesBack.ShouldBe(3);
        h.Logs.WithEventId(1899).Count().ShouldBe(2);
        h.Logs.WithEventId(1899).Last().Properties["Count"].ShouldBe(2L, "with the one not logged before");
    }

    [Fact]
    public async Task IRT_U_181_Reports_lost_before_the_sink_are_rejected_and_logged_once_an_hour()
    {
        await using var h = new ConnectionHarness();
        await using var sink = Sink(h, out var counters);
        counters.Losses.ShouldBeNull();

        sink.CountLost(5);
        await h.AdvanceAsync(TimeSpan.FromMinutes(1));
        sink.CountLost(7);

        counters.Rejected.ShouldBe(12);
        counters.Losses.ShouldBe(new ConnectionLosses(12, h.Clock.GetUtcNow()));
        h.Logs.WithEventId(1913).ShouldHaveSingleItem().Properties["Count"].ShouldBe(5L);

        await h.AdvanceAsync(TimeSpan.FromHours(1));
        sink.CountLost(1);
        h.Logs.WithEventId(1913).Count().ShouldBe(2);
        h.Logs.WithEventId(1913).Last().Properties["Count"].ShouldBe(8L, "with those not logged before");
    }

    [Fact]
    public async Task SNMP_U_017_Connections_sharing_a_UDP_key_share_one_socket_and_both_receive_every_datagram()
    {
        await using var h = new ConnectionHarness();
        var secrets = new SecretAccessor(ConnectionId.New(), new Dictionary<string, SecretId>(), h.Vault, new SecretRedaction([]), h.Logger);
        InboundEndpoints Endpoints(bool permitted) =>
            new(ConnectionId.New(), h.Router, secrets, new HashSet<string>(), false, false, h.Logger, h.Udp, permitted);

        var received = new[] { new List<string>(), new List<string>() };
        Func<UdpDatagram, CancellationToken, ValueTask> Handler(int index) => async (datagram, ct) =>
        {
            lock (received[index])
            {
                received[index].Add(Encoding.ASCII.GetString(datagram.Data.Span));
            }

            if (index == 0)
            {
                await datagram.Reply!(Encoding.ASCII.GetBytes("ack"), ct);
            }
        };

        // Without the inboundUdp permission: refused.
        Should.Throw<UnauthorizedAccessException>(() => Endpoints(permitted: false).RegisterUdpAsync(0, IPAddress.Loopback, "snmp-traps", Handler(0), Ct).AsTask());

        var port = TestPorts.Free();
        await using var first = Endpoints(permitted: true);
        await using var second = Endpoints(permitted: true);
        var a = await first.RegisterUdpAsync(port, IPAddress.Loopback, "snmp-traps", Handler(0), Ct);
        var b = await second.RegisterUdpAsync(port, IPAddress.Loopback, "snmp-traps", Handler(1), Ct);
        h.Udp.Count.ShouldBe(1, "one socket per (port, bind address)");
        a.Address.ShouldBe(b.Address);
        Should.Throw<InvalidOperationException>(() => Endpoints(permitted: true).RegisterUdpAsync(port, IPAddress.Loopback, "other", Handler(1), Ct).AsTask());
        Should.Throw<InvalidOperationException>(() => Endpoints(permitted: true).RegisterUdpAsync(port, IPAddress.Loopback, null, Handler(1), Ct).AsTask());

        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await sender.SendAsync(Encoding.ASCII.GetBytes("trap-1"), new IPEndPoint(IPAddress.Loopback, port), Ct);
        var reply = await sender.ReceiveAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System, Ct);
        Encoding.ASCII.GetString(reply.Buffer).ShouldBe("ack", "the reply leaves from the receiving socket to the sender");
        await Eventually.UntilAsync(() => received.All(r => r.Count == 1), because: "both connections receive the datagram", ct: Ct);

        // Unregistering one connection keeps the socket for the other; the last one closes it.
        await a.DisposeAsync();
        await sender.SendAsync(Encoding.ASCII.GetBytes("trap-2"), new IPEndPoint(IPAddress.Loopback, port), Ct);
        await Eventually.UntilAsync(() => received[1].Count == 2, because: "the remaining connection still receives", ct: Ct);
        received[0].Count.ShouldBe(1);
        await b.DisposeAsync();
        h.Udp.Count.ShouldBe(0);

        // A port used by another program fails with the socket error.
        using var squatter = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var taken = ((IPEndPoint)squatter.Client.LocalEndPoint!).Port;
        Should.Throw<SocketException>(() => first.RegisterUdpAsync(taken, IPAddress.Loopback, "snmp-traps", Handler(0), Ct).AsTask());
    }

    [Fact]
    public async Task IRT_U_066_Gate_size_is_the_connection_setting_then_the_manifest_limit_then_four()
    {
        await using var h = new ConnectionHarness();
        h.Host.Limits = new ConnectorLimitsDoc(MaxConcurrency: 7);
        var fromManifest = await h.StartedAsync(name: "Manifest");
        h.Host.Created.Single().Context.Gate.MaxConcurrency.ShouldBe(7);

        var overridden = await h.Manager.CreateAsync(h.NewConnection("Setting", """{ "host": "a", "maxConcurrency": 2 }"""), ConnectionHarness.Ctx, Ct);
        await h.WaitForAsync(overridden.Value, ConnectionState.Connected);
        h.Host.Created.Single(c => c.Context.Connection.Id == overridden.Value.Value).Context.Gate.MaxConcurrency.ShouldBe(2);

        var json = (string text) => JsonDocument.Parse(text).RootElement;
        ConnectorContextFactory.ResolveMaxConcurrency(json("{}"), null).ShouldBe(ConnectorContextFactory.DefaultMaxConcurrency);
        ConnectorContextFactory.ResolveMaxConcurrency(json("{}"), 9).ShouldBe(9);
        ConnectorContextFactory.ResolveMaxConcurrency(json("""{"maxConcurrency":3}"""), 9).ShouldBe(3);
        ConnectorContextFactory.ResolveMaxConcurrency(json("""{"maxConcurrency":0}"""), 9).ShouldBe(9);
        ConnectorContextFactory.ResolveMaxConcurrency(json("""{"maxConcurrency":"many"}"""), null).ShouldBe(ConnectorContextFactory.DefaultMaxConcurrency);
        h.Manager.GetStatus(fromManifest).State.ShouldBe(ConnectionState.Connected);
    }

    [Fact]
    public async Task IRT_U_067_Report_before_the_first_map_rebuild_is_deferred_not_unknown()
    {
        await using var h = new ConnectionHarness();
        var (sink, map, counters) = SinkWithEmptyMap(h, out var id);
        await using var disposableSink = sink;
        map.Ready.ShouldBeFalse("the eager pre-connect preload does not mark it ready");

        // Simulates ConnectorBase (INT §9): reports observations right after Connected, racing the reconcile + first
        // DeviceMap rebuild that same report triggers (IRT §7.2, §7.4).
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("open"));
        sink.ReportEvent(_d1, "doorPosition.forced");
        sink.ReportServerHealth("root", Connectivity.Online);
        (await sink.FlushAsync(Ct)).ShouldBe(new SinkFlushResult(0, 0, 0), "deferred, not counted unknown yet");
        counters.Unknown.ShouldBe(0);
        sink.Buffered.ShouldBe(3);

        // The reconcile imports the server/device; ConnectionRuntime.RebuildMap rebuilds and marks the map ready.
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "d1");
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        map.MarkRebuilt();
        map.Ready.ShouldBeTrue();

        (await sink.FlushAsync(Ct)).ShouldBe(new SinkFlushResult(3, 0, 0), "every deferred report resolves once the map is rebuilt");
        counters.Unknown.ShouldBe(0);
        sink.Buffered.ShouldBe(0);
    }

    [Fact]
    public async Task IRT_U_068_Report_for_a_device_never_imported_is_unknown_once_the_map_is_ready()
    {
        await using var h = new ConnectionHarness();
        var (sink, map, counters) = SinkWithEmptyMap(h, out var id);
        await using var disposableSink = sink;

        // The first rebuild happened (reconcile completed), but this device was never imported: genuinely unknown.
        h.Registry.AddServer(id, "root");
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        map.MarkRebuilt();

        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("open"));
        sink.ReportServerHealth("other-root", Connectivity.Online);

        counters.Unknown.ShouldBe(0, "held: a reconcile may still import them (IRT-U-070)");
        sink.Buffered.ShouldBe(2);

        await h.AdvanceAsync(h.Options.UnknownDeviceHold);

        counters.Unknown.ShouldBe(2, "the hold ended without an import: dropped as unknown");
        counters.Rejected.ShouldBe(0);
        sink.Buffered.ShouldBe(0, "nothing is held back once the hold ended");
    }

    [Fact]
    public async Task IRT_U_069_Deferred_buffer_is_bounded_oldest_dropped_first()
    {
        await using var h = new ConnectionHarness(o => o.SinkBuffer = 2);
        var (sink, map, counters) = SinkWithEmptyMap(h, out var id);
        await using var disposableSink = sink;

        for (var i = 0; i < 6; i++)
        {
            sink.ReportProperty(new DeviceKey("root", "d" + i), "doorPosition.position", WpValue.Int(i));
        }

        sink.Buffered.ShouldBe(4, "bounded by the sink's own capacity (SinkBuffer * 2), like the main buffer's overflow");
        counters.Rejected.ShouldBe(2, "the 2 oldest deferred reports, dropped to make room");
        counters.Losses!.Count.ShouldBe(2);

        // The map rebuilds with every device imported: only the 4 kept deferred reports resolve.
        var server = h.Registry.AddServer(id, "root");
        for (var i = 0; i < 6; i++)
        {
            h.Registry.AddDevice(server, "d" + i);
        }

        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        map.MarkRebuilt();

        // FlushAsync reports deltas since the last call: the 2 overflow drops (not reported yet) and the 4 accepted.
        (await sink.FlushAsync(Ct)).ShouldBe(new SinkFlushResult(4, 2, 0));
    }

    [Fact]
    public async Task IRT_U_070_Reports_of_a_device_created_after_the_map_is_ready_are_replayed_in_order()
    {
        await using var h = new ConnectionHarness();
        var (sink, map, counters) = SinkWithEmptyMap(h, out var id);
        await using var disposableSink = sink;
        var server = h.Registry.AddServer(id, "root");
        Rebuild(h, map, id);
        map.Ready.ShouldBeTrue("rebuilt once since connect");

        // Like a C-MQTT mapping (§6.1): the reports come first, the inventory that creates the device later.
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("open"));
        sink.ReportEvent(_d1, "doorPosition.forced");
        sink.ReportDeviceHealth(_d1, Connectivity.Online);
        sink.ReportServerHealth("dynamic", Connectivity.Online);
        sink.ReportProperty(_d1, "doorPosition.position", WpValue.Enum("closed"));
        (await sink.FlushAsync(Ct)).ShouldBe(new SinkFlushResult(0, 0, 0), "held, not counted unknown");
        sink.Buffered.ShouldBe(5);

        // A rebuild for another reason does not contain them yet: still held.
        h.Registry.AddDevice(server, "other");
        Rebuild(h, map, id);
        counters.Unknown.ShouldBe(0);
        sink.Buffered.ShouldBe(5);

        var device = h.Registry.AddDevice(server, "d1");
        var dynamicServer = h.Registry.AddServer(id, "dynamic");
        Rebuild(h, map, id);

        (await sink.FlushAsync(Ct)).ShouldBe(new SinkFlushResult(5, 0, 0));
        counters.Unknown.ShouldBe(0);
        sink.Buffered.ShouldBe(0);
        var all = h.Ingest.All;
        all.Select(o => o.Kind).ShouldBe([ObservationKind.Property, ObservationKind.Event, ObservationKind.Health, ObservationKind.Health, ObservationKind.Property]);
        all[0].Value.ShouldBe(WpValue.Enum("open"));
        all[4].Value.ShouldBe(WpValue.Enum("closed"));
        all[3].Server.ShouldBe(dynamicServer.Id);
        all.Where((_, i) => i != 3).ShouldAllBe(o => o.Device == device.Id);
    }

    [Fact]
    public async Task IRT_U_070_The_hold_ends_by_itself_and_an_unknown_device_is_held_only_once_until_imported()
    {
        await using var h = new ConnectionHarness();
        await using var sink = SinkWithEmptyMap(h, out var id, out var map, out var counters);
        var server = h.Registry.AddServer(id, "root");
        Rebuild(h, map, id);

        sink.ReportEvent(_d1, "doorPosition.forced");
        await h.AdvanceAsync(TimeSpan.FromSeconds(10));
        sink.ReportEvent(new DeviceKey("root", "d2"), "doorPosition.forced");
        await h.AdvanceAsync(h.Options.UnknownDeviceHold - TimeSpan.FromSeconds(11));
        counters.Unknown.ShouldBe(0);

        // Only the clock moves: no further report, no rebuild. Each report waits its own full time.
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        (counters.Unknown, sink.Buffered).ShouldBe((1, 1));
        await h.AdvanceAsync(TimeSpan.FromSeconds(10));
        (counters.Unknown, sink.Buffered).ShouldBe((2, 0));

        // Known to be unknown: counted at once.
        sink.ReportEvent(_d1, "doorPosition.forced");
        (counters.Unknown, sink.Buffered).ShouldBe((3, 0));

        // Imported later (by hand, for example): works; and once it is gone again, its reports are held anew.
        var device = h.Registry.AddDevice(server, "d1");
        Rebuild(h, map, id);
        sink.ReportEvent(_d1, "doorPosition.forced");
        (await sink.FlushAsync(Ct)).ShouldBe(new SinkFlushResult(1, 0, 3));
        h.Ingest.All.ShouldHaveSingleItem().Device.ShouldBe(device.Id);
        map.Update(DeviceMapSnapshot.Empty);
        map.MarkRebuilt();
        sink.ReportEvent(_d1, "doorPosition.forced");
        (counters.Unknown, sink.Buffered).ShouldBe((3, 1));
    }

    [Fact]
    public async Task IRT_U_070_The_hold_is_bounded_per_target_and_in_all_and_keeps_the_first_reports()
    {
        await using var h = new ConnectionHarness();
        await using var sink = SinkWithEmptyMap(h, out var id, out var map, out var counters);
        var server = h.Registry.AddServer(id, "root");
        var known = h.Registry.AddDevice(server, "known");
        Rebuild(h, map, id);

        // A chatty device keeps its first reports; the rest is unknown at once.
        for (var i = 0; i < ObservationSink.MaxHeldPerTarget + 5; i++)
        {
            sink.ReportProperty(_d1, "analogValue.value", WpValue.Int(i));
        }

        (counters.Unknown, sink.Buffered).ShouldBe((5, ObservationSink.MaxHeldPerTarget));

        // Many ids fill the hold; what comes beyond is unknown at once and evicts nothing.
        for (var i = 0; i < ObservationSink.MaxHeld; i++)
        {
            sink.ReportEvent(new DeviceKey("root", "random" + i), "doorPosition.forced");
        }

        counters.Unknown.ShouldBe(5 + ObservationSink.MaxHeldPerTarget);
        sink.Buffered.ShouldBe(ObservationSink.MaxHeld);
        counters.Rejected.ShouldBe(0, "a full hold rejects nothing: what it refuses is unknown");

        // Meanwhile the reports of a known device go through at once.
        sink.ReportEvent(new DeviceKey("root", "known"), "doorPosition.forced");
        (await sink.FlushAsync(Ct)).Accepted.ShouldBe(1);
        h.Ingest.All.ShouldHaveSingleItem().Device.ShouldBe(known.Id);

        var device = h.Registry.AddDevice(server, "d1");
        Rebuild(h, map, id);
        (await sink.FlushAsync(Ct)).Accepted.ShouldBe(ObservationSink.MaxHeldPerTarget);
        h.Ingest.All.Where(o => o.Device == device.Id).Select(o => o.Value).ToArray()
            .ShouldBe([.. Enumerable.Range(0, ObservationSink.MaxHeldPerTarget).Select(i => WpValue.Int(i))]);

        // Random ids for ever: neither the hold nor the memory of ended holds grows, and every report is counted.
        var reported = 5 + ObservationSink.MaxHeldPerTarget + (ObservationSink.MaxHeld - ObservationSink.MaxHeldPerTarget);
        for (var round = 0; round < 3; round++)
        {
            await h.AdvanceAsync(h.Options.UnknownDeviceHold);
            (counters.Unknown, sink.Buffered).ShouldBe((reported, 0));
            sink.RememberedUnknown.ShouldBeLessThanOrEqualTo(ObservationSink.MaxHeld);
            for (var i = 0; i < ObservationSink.MaxHeld; i++)
            {
                sink.ReportEvent(new DeviceKey("root", $"more{round}-{i}"), "doorPosition.forced");
            }

            reported += ObservationSink.MaxHeld;
        }
    }

    [Fact]
    public async Task IRT_U_070_A_newer_report_never_overtakes_the_held_ones_of_its_target()
    {
        await using var h = new ConnectionHarness();
        await using var sink = SinkWithEmptyMap(h, out var id, out var map, out var counters);
        var server = h.Registry.AddServer(id, "root");
        Rebuild(h, map, id);
        sink.ReportProperty(_d1, "analogValue.value", WpValue.Int(1));
        sink.ReportProperty(_d1, "analogValue.value", WpValue.Int(2));
        sink.ReportServerHealth("dynamic", Connectivity.Offline);
        h.Registry.AddDevice(server, "d1");
        h.Registry.AddServer(id, "dynamic");

        // The new map is visible (its Changed event reaches the connector) before the rebuild is announced to the sink.
        map.Changed += (_, _) => sink.ReportProperty(_d1, "analogValue.value", WpValue.Int(3));
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        sink.ReportServerHealth("dynamic", Connectivity.Online);
        map.MarkRebuilt();

        (await sink.FlushAsync(Ct)).ShouldBe(new SinkFlushResult(5, 0, 0));
        h.Ingest.All.Where(o => o.Kind == ObservationKind.Property).Select(o => o.Value).ToArray()
            .ShouldBe([WpValue.Int(1), WpValue.Int(2), WpValue.Int(3)]);
        h.Ingest.All.Where(o => o.Kind == ObservationKind.Health).Select(o => o.Health!.Connectivity).ShouldBe([Connectivity.Offline, Connectivity.Online]);
        sink.LastServerHealth("dynamic")!.Connectivity.ShouldBe(Connectivity.Online, "a replay does not bring back the older connectivity");
    }

    [Fact]
    public async Task IRT_U_070_Closing_counts_what_is_still_held_as_unknown_and_keeps_nothing()
    {
        await using var h = new ConnectionHarness();
        var sink = SinkWithEmptyMap(h, out var id, out var map, out var counters);
        h.Registry.AddServer(id, "root");
        Rebuild(h, map, id);
        sink.ReportEvent(_d1, "doorPosition.forced");
        sink.ReportEvent(_d1, "doorPosition.forced");

        await sink.CloseAsync(TimeSpan.FromSeconds(5));

        (counters.Unknown, counters.Rejected, sink.Buffered).ShouldBe((2, 0, 0));
        ((int)h.Logs.WithEventId(1849).ShouldHaveSingleItem().Properties["Count"]!).ShouldBe(2, "the loss is visible");
        await h.AdvanceAsync(h.Options.UnknownDeviceHold);
        Rebuild(h, map, id);
        sink.ReportEvent(_d1, "doorPosition.forced");
        (counters.Unknown, sink.Buffered).ShouldBe((2, 0), "a closed sink neither holds nor counts");
    }

    [Fact]
    public async Task IRT_U_081_A_flush_for_devices_waits_for_their_held_reports_only()
    {
        await using var h = new ConnectionHarness();
        await using var sink = SinkWithEmptyMap(h, out var id, out var map, out _);
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "known");
        Rebuild(h, map, id);
        var known = new DeviceKey("root", "known");
        var never = new DeviceKey("root", "never");
        sink.ReportEvent(_d1, "doorPosition.forced");
        sink.ReportEvent(never, "doorPosition.forced");
        sink.ReportEvent(known, "doorPosition.forced");

        var imported = sink.FlushAsync([_d1, known], Ct).AsTask();
        var unknown = sink.FlushAsync([never], Ct).AsTask();
        await sink.FlushAsync([known], Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        (imported.IsCompleted, unknown.IsCompleted).ShouldBe((false, false), "a crash now loses both reports");

        // A rebuild that does not contain them changes nothing; one that does delivers, and only then the flush completes.
        Rebuild(h, map, id);
        imported.IsCompleted.ShouldBeFalse();
        var device = h.Registry.AddDevice(server, "d1");
        Rebuild(h, map, id);
        await imported.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        h.Ingest.All.Count(o => o.Device == device.Id).ShouldBe(1, "durable when the flush completes");
        unknown.IsCompleted.ShouldBeFalse();

        // Never imported: dropped when the hold ends, and the flush completes. The source is acknowledged, else it would send
        // the report of an unknown device for ever.
        await h.AdvanceAsync(h.Options.UnknownDeviceHold);
        (await unknown.WaitAsync(TimeSpan.FromSeconds(10), Ct)).UnknownDevices.ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_081_A_flush_for_devices_is_cancelled_when_the_sink_closes_first()
    {
        await using var h = new ConnectionHarness();
        var sink = SinkWithEmptyMap(h, out var id, out var map, out _);
        h.Registry.AddServer(id, "root");
        Rebuild(h, map, id);
        sink.ReportEvent(_d1, "doorPosition.forced");
        var flush = sink.FlushAsync([_d1], Ct).AsTask();
        var settle = sink.SettleAsync("root", "d1", Ct);

        await sink.CloseAsync(TimeSpan.FromSeconds(5));

        await Should.ThrowAsync<OperationCanceledException>(() => flush);
        await Should.ThrowAsync<OperationCanceledException>(() => settle);
        await Should.ThrowAsync<OperationCanceledException>(() => sink.FlushAsync([_d1], Ct).AsTask());
    }

    [Fact]
    public async Task IRT_U_081_The_first_rebuild_keeps_the_wait_for_what_it_does_not_contain()
    {
        await using var h = new ConnectionHarness();
        await using var sink = SinkWithEmptyMap(h, out var id, out var map, out _);
        sink.ReportEvent(_d1, "doorPosition.forced");
        var flush = sink.FlushAsync([_d1], Ct).AsTask();

        // The first rebuild replays everything and holds anew what does not resolve.
        var server = h.Registry.AddServer(id, "root");
        Rebuild(h, map, id);
        flush.IsCompleted.ShouldBeFalse();

        h.Registry.AddDevice(server, "d1");
        Rebuild(h, map, id);
        await flush.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        h.Ingest.All.Count.ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_082_A_held_report_keeps_the_time_and_the_id_it_was_reported_with()
    {
        await using var h = new ConnectionHarness();
        await using var sink = SinkWithEmptyMap(h, out var id, out var map, out _);
        var server = h.Registry.AddServer(id, "root");
        Rebuild(h, map, id);
        var reported = h.Clock.GetUtcNow();
        var own = reported - TimeSpan.FromMinutes(3);
        var given = Guid.CreateVersion7();
        sink.ReportAs(given, () => sink.ReportEvent(_d1, "doorPosition.forced"));
        sink.ReportProperty(_d1, "analogValue.value", WpValue.Int(1));
        sink.ReportDeviceHealth(_d1, Connectivity.Online);
        sink.ReportEvent(_d1, "doorPosition.forced", sourceTime: own);
        sink.ReportServerHealth("dynamic", Connectivity.Online);
        sink.ReportServerProperty("dynamic", "analogValue.value", WpValue.Int(1));

        await h.AdvanceAsync(TimeSpan.FromSeconds(20));
        h.Registry.AddDevice(server, "d1");
        h.Registry.AddServer(id, "dynamic");
        Rebuild(h, map, id);
        sink.ReportDeviceHealth(_d1, Connectivity.Offline);
        await sink.FlushAsync(Ct);

        h.Ingest.All.Select(o => o.SourceTime).ShouldBe([reported, reported, reported, own, reported, reported, null], "a report that was not held is timed by the ingest");
        h.Ingest.All[0].Id.ShouldBe(given);
        h.Ingest.All.Select(o => o.Id).Distinct().Count().ShouldBe(7);
    }

    [Fact]
    public async Task IRT_U_207_An_event_with_a_key_has_the_same_id_each_time_it_is_read_and_no_other_event_has_it()
    {
        await using var h = new ConnectionHarness();
        await using var sink = SinkWithEmptyMap(h, out var id, out var map, out _);
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "d2");
        Rebuild(h, map, id);
        var at = h.Clock.GetUtcNow().AddDays(-3);
        Dictionary<string, WpValue> payload = new() { ["a"] = WpValue.Int(1), ["b"] = WpValue.String("x") };
        Dictionary<string, WpValue> sameInOtherOrder = new() { ["b"] = WpValue.String("x"), ["a"] = WpValue.Int(1) };
        var d2 = new DeviceKey("root", "d2");

        // Held until d1 is imported, once under an id of its host.
        sink.ReportKeyedEvent(_d1, "doorPosition.forced", "7", at, payload);
        sink.ReportAs(Guid.CreateVersion7(), () => sink.ReportKeyedEvent(_d1, "doorPosition.forced", "7", at, sameInOtherOrder));
        h.Registry.AddDevice(server, "d1");
        Rebuild(h, map, id);
        sink.ReportKeyedEvent(_d1, "doorPosition.forced", "7", at, payload);
        sink.ReportReplayedEvent(_d1, "doorPosition.forced", payload, at, "7");
        await sink.FlushAsync(Ct);
        var same = h.Ingest.All.Select(o => o.Id).ToList();
        same.Count.ShouldBe(4);
        var known = same.Distinct().ShouldHaveSingleItem();
        known.Version.ShouldBe(8);

        sink.ReportKeyedEvent(d2, "doorPosition.forced", "7", at, payload);
        sink.ReportKeyedEvent(_d1, "doorPosition.heldOpen", "7", at, payload);
        sink.ReportKeyedEvent(_d1, "doorPosition.forced", "8", at, payload);
        sink.ReportKeyedEvent(_d1, "doorPosition.forced", "7", at.AddMilliseconds(1), payload);
        sink.ReportKeyedEvent(_d1, "doorPosition.forced", "7", at, new Dictionary<string, WpValue>(payload) { ["a"] = WpValue.Int(2) });
        sink.ReportKeyedEvent(_d1, "doorPosition.forced", "7", at);
        await sink.FlushAsync(Ct);
        h.Ingest.All.Skip(4).Select(o => o.Id).Append(known).ShouldBeUnique();
        h.Ingest.All.Count.ShouldBe(10);

        // Without a key each report is one of its own, as before.
        sink.ReportKeyedEvent(_d1, "doorPosition.forced", string.Empty, at, payload);
        sink.ReportEvent(_d1, "doorPosition.forced", payload, at);
        await sink.FlushAsync(Ct);
        h.Ingest.All.Skip(10).ShouldAllBe(o => o.Id.Version == 7);

        // Another connection with the same names of devices.
        await using var other = Sink(h, out _);
        other.ReportKeyedEvent(_d1, "doorPosition.forced", "7", at, payload);
        await other.FlushAsync(Ct);
        h.Ingest.All[^1].Id.ShouldNotBe(known);
    }

    private static ObservationSink SinkWithEmptyMap(ConnectionHarness h, out ConnectionId id, out DeviceMap map, out ConnectionCounterSource counters)
    {
        (var sink, map, counters) = SinkWithEmptyMap(h, out id);
        return sink;
    }

    private static void Rebuild(ConnectionHarness h, DeviceMap map, ConnectionId id)
    {
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        map.MarkRebuilt();
    }
}
