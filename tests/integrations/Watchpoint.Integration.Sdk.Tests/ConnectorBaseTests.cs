using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Sdk.Tests;

public sealed class ConnectorBaseTests
{
    private sealed class FakeConnectorContext : IConnectorContext
    {
        public ConnectionInfo Connection { get; } = new(Guid.NewGuid(), "TestConn", "pkg.test", "1.0", "testServer", "en-US");
        public System.Text.Json.JsonElement Settings => default;
        public T GetSettings<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) => throw new NotImplementedException();
        public ISecretAccessor Secrets => throw new NotImplementedException();
        public IObservationSink Sink => FakeSink;
        public IDeviceMap Devices => FakeDevices;
        public IConnectionStore Store => throw new NotImplementedException();
        public IConnectorScheduler Scheduler => throw new NotImplementedException();
        public IRequestGate Gate => throw new NotImplementedException();
        public IConnectionHealth Health => FakeHealth;
        public ISecureHttp Http => throw new NotImplementedException();
        public IInboundEndpoints Inbound => throw new NotImplementedException();
        public IConnectorMetrics Metrics => throw new NotImplementedException();
        public ILoggerFactory Logging { get; } = NullLoggerFactory.Instance;
        public TimeProvider Time { get; init; } = TimeProvider.System;
        public CancellationToken Stopping => StoppingCts.Token;

        public CancellationTokenSource StoppingCts { get; } = new();
        public FakeHealthReport FakeHealth { get; } = new();
        public FakeObservationSink FakeSink { get; } = new();
        public FakeDeviceMap FakeDevices { get; } = new();
    }

    private sealed class FakeDeviceMap : IDeviceMap
    {
        public IReadOnlyCollection<DeviceHandle> All => [];

        public bool TryGet(DeviceKey key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DeviceHandle? handle)
        {
            handle = null;
            return false;
        }

        public event EventHandler<DeviceMapChangedEventArgs>? Changed;

        public bool HasSubscribers => Changed is not null;

        public void Add(params DeviceHandle[] added) => Changed?.Invoke(this, new DeviceMapChangedEventArgs(added, [], []));
    }

    private sealed class FakeHealthReport : IConnectionHealth
    {
        public List<(ConnectionStatus Status, ConnectorMessage? Reason)> Reports { get; } = [];

        /// <summary>Called after a report is recorded, on the reporting thread.</summary>
        public Action<ConnectionStatus>? Reported { get; set; }

        public void Report(ConnectionStatus status, ConnectorMessage? reason = null)
        {
            lock (Reports)
            {
                Reports.Add((status, reason));
            }

            Reported?.Invoke(status);
        }
    }

    private sealed class FakeObservationSink : IObservationSink
    {
        public List<(string ServerId, Connectivity Connectivity, string? Reason)> ServerHealthReports { get; } = [];

        public void ReportDeviceHealth(DeviceKey device, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null) { }
        public void ReportEvent(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload = null, DateTimeOffset? sourceTime = null) { }
        public void ReportInventoryChanged(InventorySnapshot partialOrComplete) { }
        public void ReportProperty(DeviceKey device, string propertyPath, WpValue value, Quality quality = Quality.Good, DateTimeOffset? sourceTime = null, string? unit = null, Guid? causedByCommand = null) { }
        public void ReportServerProperty(string serverNativeId, string propertyPath, WpValue value, Quality quality = Quality.Good, DateTimeOffset? sourceTime = null) { }

        public void ReportServerHealth(string serverNativeId, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null)
        {
            lock (ServerHealthReports)
            {
                ServerHealthReports.Add((serverNativeId, connectivity, reason));
            }
        }

        public ValueTask<SinkFlushResult> FlushAsync(CancellationToken ct) => ValueTask.FromResult(new SinkFlushResult(0, 0, 0));
    }

    private sealed class TestConnector : ConnectorBase, IStateRefresh, IEventCatchUp
    {
        public int ConnectAttempts { get; private set; }
        public int FailuresBeforeSuccess { get; set; }
        public int DisconnectCalls { get; private set; }
        public int RefreshCalls { get; private set; }
        public System.Collections.Concurrent.ConcurrentQueue<RefreshScope> RefreshScopes { get; } = new();
        public int CatchUpCalls { get; private set; }
        public TaskCompletionSource ConnectedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override ValueTask ConnectOnceAsync(CancellationToken ct)
        {
            ConnectAttempts++;
            if (ConnectAttempts <= FailuresBeforeSuccess)
            {
                throw new SocketException((int)SocketError.ConnectionRefused);
            }
            return ValueTask.CompletedTask;
        }

        private volatile TaskCompletionSource _session = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Root { get; set; } = "root";

        protected override string RootServerNativeId => Root;

        public void Alive(TimeSpan validFor = default) => ReportAlive(validFor);

        public void Degraded() => ReportDegraded(ConnectorMessage.Of("test.degraded"));

        /// <summary>Ends the current session as if the peer closed it: <c>RunConnectedAsync</c> returns normally.</summary>
        public void EndSession() => _session.TrySetResult();

        protected override async ValueTask RunConnectedAsync(CancellationToken ct)
        {
            var session = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _session = session;
            ConnectedTcs.TrySetResult();
            using var reg = ct.Register(() => session.TrySetCanceled(ct));
            await session.Task.ConfigureAwait(false);
        }

        protected override ValueTask DisconnectAsync(CancellationToken ct)
        {
            DisconnectCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask RefreshAsync(RefreshScope scope, CancellationToken ct)
        {
            RefreshCalls++;
            RefreshScopes.Enqueue(scope);
            return ValueTask.CompletedTask;
        }

        public ValueTask CatchUpAsync(CancellationToken ct)
        {
            CatchUpCalls++;
            return ValueTask.CompletedTask;
        }

        public override ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) =>
            ValueTask.FromResult(ConnectionTestResult.Succeeded(new ServerIdentity("TestModel", "1.0", null, new Dictionary<string, string>())));

        public override ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) =>
            ValueTask.FromResult(new InventorySnapshot([], [], false));
    }

    [Fact]
    public async Task INT_U_011_ConnectorBase_StartAsync_returns_immediately_loop_connects()
    {
        var clock = TestTime.CreateProvider();
        var context = new FakeConnectorContext { Time = clock };
        var connector = new TestConnector { FailuresBeforeSuccess = 2 };

        await connector.InitializeAsync(context, TestContext.Current.CancellationToken);

        var startTask = connector.StartAsync(TestContext.Current.CancellationToken);
        startTask.IsCompleted.ShouldBeTrue();

        // Wait until 1st attempt has run and failed
        for (var i = 0; i < 1000 && context.FakeHealth.Reports.Count < 2; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, TestContext.Current.CancellationToken);
        }
        context.FakeHealth.Reports.Count.ShouldBeGreaterThanOrEqualTo(2);
        context.FakeHealth.Reports[0].Status.ShouldBe(ConnectionStatus.Connecting);
        context.FakeHealth.Reports[1].Status.ShouldBe(ConnectionStatus.Disconnected);

        // Advance past 1st reconnect delay (1s ±20%). Step the clock: the delay timer may not
        // exist yet when the Disconnected report is visible, so a single Advance can be lost.
        for (var i = 0; i < 400 && context.FakeHealth.Reports.Count < 4; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, TestContext.Current.CancellationToken);
        }
        context.FakeHealth.Reports.Count.ShouldBeGreaterThanOrEqualTo(4);
        context.FakeHealth.Reports[2].Status.ShouldBe(ConnectionStatus.Connecting);
        context.FakeHealth.Reports[3].Status.ShouldBe(ConnectionStatus.Disconnected);

        // Advance past 2nd reconnect delay (2s ±20%), stepping for the same reason.
        for (var i = 0; i < 400 && !connector.ConnectedTcs.Task.IsCompleted; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, TestContext.Current.CancellationToken);
        }

        await connector.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System, TestContext.Current.CancellationToken);

        var statuses = context.FakeHealth.Reports.Select(r => r.Status).ToList();
        statuses.ShouldContain(ConnectionStatus.Connecting);
        statuses.ShouldContain(ConnectionStatus.Disconnected);
        statuses.Last().ShouldBe(ConnectionStatus.Connected);

        await connector.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void INT_U_012_ConnectorBase_reconnect_delays()
    {
        var connector = new TestConnector();
        double[] baseSeconds = [1, 2, 4, 8, 16, 32, 60];

        for (var attempt = 1; attempt <= 7; attempt++)
        {
            var expectedBase = baseSeconds[attempt - 1];
            var min = TimeSpan.FromSeconds(expectedBase * 0.79);
            var max = TimeSpan.FromSeconds(expectedBase * 1.21);

            for (var sample = 0; sample < 10; sample++)
            {
                var delay = connector.GetReconnectDelay(attempt);
                delay.ShouldBeGreaterThanOrEqualTo(min);
                delay.ShouldBeLessThanOrEqualTo(max);
            }
        }
    }

    [Fact]
    public async Task INT_U_013_ConnectorBase_OnConnected_calls_refresh_and_catch_up_when_implemented()
    {
        var clock = TestTime.CreateProvider();
        var context = new FakeConnectorContext { Time = clock };
        var connector = new TestConnector { FailuresBeforeSuccess = 0 };

        await connector.InitializeAsync(context, TestContext.Current.CancellationToken);
        await connector.StartAsync(TestContext.Current.CancellationToken);

        await connector.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), clock, TestContext.Current.CancellationToken);

        connector.RefreshCalls.ShouldBe(1);
        connector.CatchUpCalls.ShouldBe(1);

        await connector.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task INT_U_043_ConnectorBase_reports_Disconnected_when_the_session_ends_without_stop()
    {
        var clock = TestTime.CreateProvider();
        var context = new FakeConnectorContext { Time = clock };
        var connector = new TestConnector();
        await connector.InitializeAsync(context, TestContext.Current.CancellationToken);
        await connector.StartAsync(TestContext.Current.CancellationToken);
        await connector.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System, TestContext.Current.CancellationToken);

        connector.EndSession();

        await Eventually.UntilAsync(
            () => Snapshot(context).Any(r => r.Status == ConnectionStatus.Disconnected),
            TimeSpan.FromSeconds(5),
            ct: TestContext.Current.CancellationToken);
        var reports = Snapshot(context);
        reports.First(r => r.Status == ConnectionStatus.Disconnected).Reason!.Key.ShouldBe("connection.closed");
        reports.Select(r => r.Status).Take(3)
            .ShouldBe([ConnectionStatus.Connecting, ConnectionStatus.Connected, ConnectionStatus.Disconnected]);

        // Stopping is not a peer close: no further Disconnected report.
        await connector.StopAsync(TestContext.Current.CancellationToken);
        Snapshot(context).Count(r => r.Status == ConnectionStatus.Disconnected).ShouldBe(1);

        static List<(ConnectionStatus Status, ConnectorMessage? Reason)> Snapshot(FakeConnectorContext context)
        {
            lock (context.FakeHealth.Reports)
            {
                return [.. context.FakeHealth.Reports];
            }
        }
    }

    [Fact]
    public async Task INT_U_044_ConnectorBase_reports_the_root_server_Unknown_when_lost_and_Online_when_reconnected()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = TestTime.CreateProvider();
        var context = new FakeConnectorContext { Time = clock };
        var connector = new TestConnector { Root = "panel-1" };
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        await connector.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System, ct);

        // The first connect leaves server health to the connector.
        Reports().ShouldBeEmpty();

        connector.EndSession();
        await Eventually.UntilAsync(() => Reports().Count == 1, TimeSpan.FromSeconds(5), ct: ct);

        // Past the reconnect back-off (1 s ±20%), stepping the clock: the delay timer may not exist yet.
        for (var i = 0; i < 400 && Reports().Count < 2; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, ct);
        }

        await connector.StopAsync(ct);

        // The overridable root id is used for both reports: Unknown on the loss, Online once reconnected (INT §9).
        var reports = Reports();
        reports.ShouldAllBe(r => r.ServerId == "panel-1");
        reports[0].Connectivity.ShouldBe(Connectivity.Unknown);
        reports[0].Reason.ShouldBe("connectionLost");
        reports[1].Connectivity.ShouldBe(Connectivity.Online);

        List<(string ServerId, Connectivity Connectivity, string? Reason)> Reports()
        {
            lock (context.FakeSink.ServerHealthReports)
            {
                return [.. context.FakeSink.ServerHealthReports];
            }
        }
    }

    [Fact]
    public async Task INT_U_053_ConnectorBase_reports_no_server_health_where_there_is_no_root_server()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = TestTime.CreateProvider();
        var context = new FakeConnectorContext { Time = clock };
        var connector = new TestConnector { Root = "" };
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        await connector.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System, ct);

        connector.EndSession();
        await Eventually.UntilAsync(
            () =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(100));
                return Connected() == 2;
            },
            TimeSpan.FromSeconds(5),
            ct: ct);
        await connector.StopAsync(ct);

        lock (context.FakeSink.ServerHealthReports)
        {
            context.FakeSink.ServerHealthReports.ShouldBeEmpty();
        }

        int Connected()
        {
            lock (context.FakeHealth.Reports)
            {
                return context.FakeHealth.Reports.Count(r => r.Status == ConnectionStatus.Connected);
            }
        }
    }

    [Fact]
    public async Task INT_U_042_ConnectorBase_refreshes_devices_added_to_the_map_while_connected()
    {
        var ct = TestContext.Current.CancellationToken;
        var context = new FakeConnectorContext();
        var connector = new TestConnector { FailuresBeforeSuccess = 0 };
        var door = new DeviceHandle(new DeviceKey("root", "door-1"), "ac.door", "1.0.0", new Dictionary<string, WpValue>(), []);

        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        await connector.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        context.FakeDevices.Add(door);
        context.FakeDevices.Add(); // nothing added (an update or removal): no refresh

        await Eventually.UntilAsync(() => connector.RefreshScopes.Count == 2, TimeSpan.FromSeconds(5), ct: ct);
        var scopes = connector.RefreshScopes.ToArray();
        scopes[0].ShouldBe(RefreshScope.All);
        scopes[1].Devices.ShouldBe([door]);
        scopes[1].IncludeServers.ShouldBeFalse();

        await connector.StopAsync(ct);
        context.FakeDevices.HasSubscribers.ShouldBeFalse();
    }

    [Fact]
    public async Task INT_U_014_ConnectorBase_disconnection_reports_root_server_health_Unknown_with_reason()
    {
        var clock = TestTime.CreateProvider();
        var context = new FakeConnectorContext { Time = clock };
        var connector = new TestConnector { FailuresBeforeSuccess = 1 };

        await connector.InitializeAsync(context, TestContext.Current.CancellationToken);
        await connector.StartAsync(TestContext.Current.CancellationToken);

        // First failure triggers disconnect
        for (var i = 0; i < 50 && context.FakeSink.ServerHealthReports.Count == 0; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, TestContext.Current.CancellationToken);
        }

        context.FakeSink.ServerHealthReports.ShouldContain(r =>
            r.ServerId == "root" && r.Connectivity == Connectivity.Unknown && r.Reason == "connectionLost");

        await connector.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task INT_U_015_ConnectorBase_StopAsync_cancels_loop_and_calls_DisconnectAsync_once()
    {
        var clock = TestTime.CreateProvider();
        var context = new FakeConnectorContext { Time = clock };
        var connector = new TestConnector { FailuresBeforeSuccess = 0 };

        await connector.InitializeAsync(context, TestContext.Current.CancellationToken);
        await connector.StartAsync(TestContext.Current.CancellationToken);

        await connector.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), clock, TestContext.Current.CancellationToken);

        connector.DisconnectCalls.ShouldBe(0);

        await connector.StopAsync(TestContext.Current.CancellationToken);
        connector.DisconnectCalls.ShouldBe(1);

        // Calling Stop again should not invoke DisconnectAsync again
        await connector.DisposeAsync();
        connector.DisconnectCalls.ShouldBe(1);
    }

    [Fact]
    public void INT_U_061_Every_message_of_the_SDK_has_a_text_in_every_language()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "global.json")))
        {
            root = root.Parent!;
        }

        var keys = Directory.GetFiles(Path.Combine(root.FullName, "src", "integrations", "Watchpoint.Integration.Sdk"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "ConnectorMessage\\.Of\\(\"([^\"]+)\"").Select(m => m.Groups[1].Value)).Distinct().ToList();
        keys.Count.ShouldBeGreaterThan(5);
        foreach (var language in new[] { "en", "fr", "ar" })
        {
            using var app = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "src", "ui", "packages", "i18n", "locales", language, "app.json")));
            var texts = app.RootElement.GetProperty("config").GetProperty("integrations").GetProperty("sdk");
            keys.Where(k => !k.StartsWith("connection.", StringComparison.Ordinal) || !texts.TryGetProperty(k["connection.".Length..], out _)).ShouldBeEmpty(language);
        }
    }

    [Fact]
    public void INT_U_016_ConnectorBase_exception_mapping_to_failure_categories()
    {
        var connector = new TestConnector();

        var (cat1, _) = connector.MapFailure(new SocketException((int)SocketError.HostUnreachable));
        cat1.ShouldBe(FailureCategory.Unreachable);

        var (cat2, _) = connector.MapFailure(new AuthenticationException("TLS failed"));
        cat2.ShouldBe(FailureCategory.TlsError);

        var (cat3, _) = connector.MapFailure(new TimeoutException("Timed out"));
        cat3.ShouldBe(FailureCategory.Timeout);

        var (cat4, _) = connector.MapFailure(new OperationCanceledException());
        cat4.ShouldBe(FailureCategory.ConnectionDown);

        var (cat5, _) = connector.MapFailure(new InvalidOperationException("Something bad"));
        cat5.ShouldBe(FailureCategory.InternalError);

        // An HTTP request hides the reason in its inner exception (INT-U-058).
        var refused = new ServerNameException("vendor.example");
        var (cat6, said) = connector.MapFailure(new HttpRequestException("The SSL connection could not be established", refused));
        cat6.ShouldBe(FailureCategory.TlsError);
        (said.Key, said.Args["host"]).ShouldBe(("connection.tls_name", "vendor.example"));
    }

    private static async Task<(TestConnector Connector, FakeConnectorContext Context, Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock)> ConnectedAsync()
    {
        var clock = TestTime.CreateProvider();
        var context = new FakeConnectorContext { Time = clock };
        var connector = new TestConnector();
        await connector.InitializeAsync(context, TestContext.Current.CancellationToken);
        await connector.StartAsync(TestContext.Current.CancellationToken);
        await connector.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);
        return (connector, context, clock);
    }

    private static ConnectionStatus[] Statuses(FakeConnectorContext context)
    {
        lock (context.FakeHealth.Reports)
        {
            return [.. context.FakeHealth.Reports.Select(r => r.Status)];
        }
    }

    [Fact]
    public async Task INT_U_049_A_quiet_connection_says_at_most_once_a_minute_that_it_is_connected()
    {
        var (connector, context, clock) = await ConnectedAsync();
        await using (connector)
        {
            for (var second = 0; second < 180; second++)
            {
                connector.Alive();
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            connector.Alive();
            Statuses(context).ShouldBe([ConnectionStatus.Connecting, ConnectionStatus.Connected,
                ConnectionStatus.Connected, ConnectionStatus.Connected, ConnectionStatus.Connected]);

            clock.Advance(TimeSpan.FromHours(1));
            Statuses(context).Length.ShouldBe(5, "without a proof nothing is said");
        }
    }

    [Fact]
    public async Task INT_U_050_A_proof_that_holds_for_an_hour_is_repeated_until_then_and_no_longer()
    {
        var (connector, context, clock) = await ConnectedAsync();
        await using (connector)
        {
            connector.Alive(TimeSpan.FromHours(1));
            connector.Alive(TimeSpan.FromSeconds(10));   // a shorter one takes nothing away
            for (var minute = 0; minute < 60; minute++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
            }

            Statuses(context).Count(s => s == ConnectionStatus.Connected).ShouldBe(61);
            for (var minute = 0; minute < 60; minute++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
            }

            Statuses(context).Count(s => s == ConnectionStatus.Connected).ShouldBe(61, "the next proof did not come");
        }
    }

    [Fact]
    public async Task INT_U_051_A_sign_of_life_never_hides_a_loss_or_a_degraded_connection()
    {
        var (connector, context, clock) = await ConnectedAsync();
        await using (connector)
        {
            connector.Alive(TimeSpan.FromHours(1));
            connector.Degraded();
            clock.Advance(TimeSpan.FromMinutes(2));
            connector.Alive(TimeSpan.FromHours(1));
            Statuses(context)[^1].ShouldBe(ConnectionStatus.Degraded);

            connector.EndSession();
            await Eventually.UntilAsync(() => Statuses(context)[^1] == ConnectionStatus.Disconnected, because: "lost",
                ct: TestContext.Current.CancellationToken);
            connector.Alive(TimeSpan.FromHours(1));
            connector.Degraded();
            Statuses(context)[^1].ShouldBe(ConnectionStatus.Disconnected);

            // Connected anew it may say so again.
            await Eventually.UntilAsync(() =>
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                return Statuses(context)[^1] == ConnectionStatus.Connected;
            }, because: "again", ct: TestContext.Current.CancellationToken);
            await Eventually.UntilAsync(() =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                connector.Alive();
                return Statuses(context)[^2..].All(s => s == ConnectionStatus.Connected);
            }, because: "a sign of life", ct: TestContext.Current.CancellationToken);
        }

        clock.Advance(TimeSpan.FromMinutes(5));
        var count = Statuses(context).Length;
        connector.Alive();
        Statuses(context).Length.ShouldBe(count, "stopped");
    }

    [Fact]
    public async Task INT_U_052_A_connection_that_is_degraded_while_it_reports_that_it_connected_stays_degraded()
    {
        var clock = TestTime.CreateProvider();
        var context = new FakeConnectorContext { Time = clock };
        await using var connector = new TestConnector();
        await connector.InitializeAsync(context, TestContext.Current.CancellationToken);
        var degraded = Task.CompletedTask;
        context.FakeHealth.Reported = status =>
        {
            if (status == ConnectionStatus.Connected && degraded.IsCompleted && Statuses(context).Length == 2)
            {
                // Another thread, which may have to wait until the connection is entered as connected.
                degraded = Task.Run(connector.Degraded);
                Task.WaitAny([degraded], TimeSpan.FromMilliseconds(300));
            }
        };

        await connector.StartAsync(TestContext.Current.CancellationToken);
        await connector.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);
        await degraded;
        clock.Advance(TimeSpan.FromMinutes(2));
        connector.Alive();

        Statuses(context).ShouldBe([ConnectionStatus.Connecting, ConnectionStatus.Connected, ConnectionStatus.Degraded]);
    }
}
