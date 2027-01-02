using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Internal.Connections;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using ConnectorStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;

namespace Watchpoint.Integrations.Tests;

/// <summary>Connections: validation, state machine, watchdog, inventory, command channel (spec IRT §7, IRT-U-026…047, 059, 060).</summary>
[Trait("layer", "U")]
[Trait("spec", "IRT")]
public sealed class ConnectionRuntimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_026_Create_connection_validates_settings()
    {
        await using var h = new ConnectionHarness();

        var created = await h.Manager.CreateAsync(h.NewConnection(settings: """{ "host": "acme.local", "port": "https", "unknown": 1 }"""), ConnectionHarness.Ctx, Ct);

        created.IsSuccess.ShouldBeFalse();
        created.Error.Code.Value.ShouldBe("common.validation.failed");
        created.Error.FieldErrors!.Select(f => f.Path).ShouldBe(["/settings/port", "/settings/unknown"], ignoreOrder: true);
        h.Manager.List().ShouldBeEmpty();
        h.Vault.Count.ShouldBe(0, "nothing is stored for a refused connection");
    }

    [Fact]
    public async Task IRT_U_202_Who_starts_stops_and_restarts_a_connection_is_in_the_audit_when_it_did_something()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var by = new ChangeContext(UserId.New(), "api");

        (await h.Manager.StopAsync(id, by, Ct)).IsSuccess.ShouldBeTrue();
        (await h.Manager.StopAsync(id, by, Ct)).IsSuccess.ShouldBeTrue();
        (await h.Manager.RestartAsync(id, by, Ct)).IsSuccess.ShouldBeFalse();
        var stopped = h.Manager.Get(id).Value;
        (await h.Manager.UpdateAsync(id, new ConnectionUpdate(Enabled: true), stopped.Version, by, Ct)).IsSuccess.ShouldBeTrue();
        (await h.Manager.StartAsync(id, by, Ct)).IsSuccess.ShouldBeTrue();
        (await h.Manager.UpdateAsync(id, new ConnectionUpdate(AutoImport: false), h.Manager.Get(id).Value.Version, by, Ct)).IsSuccess.ShouldBeTrue();
        (await h.Manager.RestartAsync(id, by, Ct)).IsSuccess.ShouldBeTrue();

        await Eventually.UntilAsync(() => h.Audit.Records.Count >= 5, because: "the entries are written", ct: Ct);
        h.Audit.Records.Select(r => (r.Action.Value, r.Severity)).ShouldBe(
            [("integrations.connectionCreated", AuditSeverity.Normal), ("integrations.connectionDisabled", AuditSeverity.Sensitive), ("integrations.connectionEnabled", AuditSeverity.Normal), ("integrations.connectionUpdated", AuditSeverity.Sensitive),
             ("integrations.connectionRestarted", AuditSeverity.Normal)]);
        h.Audit.Records.Skip(1).ShouldAllBe(r => r.Actor.Id == by.Actor!.Value.Value && r.Objects.Single().Id == id.Value && r.Outcome == AuditOutcome.Success);
    }

    [Fact]
    public async Task IRT_U_204_Who_creates_and_changes_a_connection_is_in_the_audit_with_the_fields_and_no_value()
    {
        await using var h = new ConnectionHarness();
        var by = new ChangeContext(UserId.New(), "api");
        var id = (await h.Manager.CreateAsync(h.NewConnection(startNow: false), by, Ct)).Value;
        static LocalizedName Named() => new("Ann Example", new Dictionary<string, string> { ["fr"] = "Ann Exemple" });
        Task<Result> ChangeAsync(ConnectionUpdate update) => h.Manager.UpdateAsync(id, update, h.Manager.Get(id).Value.Version, by, Ct);

        // As the page sends it: all settings, of which one is another.
        (await ChangeAsync(new ConnectionUpdate(Named(), ConnectionHarness.Json("""{ "port": 443, "host": "other.local" }"""),
            new Dictionary<string, string> { ["password"] = "An0ther-value!" }))).IsSuccess.ShouldBeTrue();

        // Saved again as it was.
        (await ChangeAsync(new ConnectionUpdate(Named(), ConnectionHarness.Json("""{ "host": "other.local", "port": 443 }"""), Enabled: false, AutoImport: true)))
            .IsSuccess.ShouldBeTrue();
        (await ChangeAsync(new ConnectionUpdate(DescribeInterval: TimeSpan.FromSeconds(1)))).IsSuccess.ShouldBeFalse();
        (await ChangeAsync(new ConnectionUpdate(DescribeInterval: TimeSpan.FromMinutes(10)))).IsSuccess.ShouldBeTrue();

        await Eventually.UntilAsync(() => h.Audit.Records.Count >= 3, because: "the entries are written", ct: Ct);
        h.Audit.Records.Select(r => r.Action.Value).ShouldBe(["integrations.connectionCreated", "integrations.connectionUpdated", "integrations.connectionUpdated"]);
        h.Audit.Records.ShouldAllBe(r => r.Actor.Id == by.Actor!.Value.Value && r.Objects.Single().Id == id.Value);
        h.Audit.Records[0].Details!.Value.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        h.Audit.Records[1].Details!.Value.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).ShouldBe(["name", "settings.host", "secrets.password"]);
        h.Audit.Records[2].Details!.Value.GetRawText().ShouldBe("""{"fields":["describeInterval"],"fieldCount":1}""");
        foreach (var value in new[] { "Ann", "other.local", "An0ther", "S3cret", "acme.local" })
        {
            h.Audit.Records.ShouldAllBe(r => !r.Details!.Value.GetRawText().Contains(value, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task IRT_U_027_Create_stores_secrets_in_vault_with_owner()
    {
        await using var h = new ConnectionHarness();

        var id = await h.CreateAsync(startNow: false);

        var create = h.Vault.Calls.ShouldHaveSingleItem();
        create.Action.ShouldBe("create");
        create.Owner.ShouldBe(new Secrets.Contracts.SecretOwner("Integrations", id.Value));
        var stored = (await h.Repository.ListAsync(Ct)).ShouldHaveSingleItem();
        stored.Secrets.ShouldBe(new Dictionary<string, SecretId> { ["password"] = create.Id });
        ConnectionColumnsText(stored).ShouldNotContain("S3cret-value!");
    }

    [Fact]
    public async Task IRT_U_028_Required_secret_missing_is_a_validation_error()
    {
        await using var h = new ConnectionHarness();

        var created = await h.Manager.CreateAsync(h.NewConnection(secrets: new Dictionary<string, string> { ["token"] = "t-1234" }), ConnectionHarness.Ctx, Ct);

        created.Error.FieldErrors!.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            f => f.Path.ShouldBe("/secrets/password"),
            f => f.Code.Value.ShouldBe(IntegrationErrors.SecretRequired));
        h.Vault.Count.ShouldBe(0);
    }

    [Fact]
    public async Task SNMP_U_013_Pattern_secret_fields_accept_any_named_instance_and_nothing_else()
    {
        await using var h = new ConnectionHarness();
        var field = new SecretFieldSchema("community", "password", false, Pattern: true);
        field.Matches("community:default").ShouldBeTrue();
        field.Matches("community:core-sw.2_b").ShouldBeTrue();
        field.Matches("community").ShouldBeFalse("a pattern field has no instance without a name");
        field.Matches("community:").ShouldBeFalse();
        field.Matches("community:bad name").ShouldBeFalse();
        field.Matches("communityX:a").ShouldBeFalse();
        field.Matches("community:" + new string('a', 65)).ShouldBeFalse();
        new SecretFieldSchema("password", "password", true).Matches("password:a").ShouldBeFalse();

        var created = await h.Manager.CreateAsync(h.NewConnection(secrets: new Dictionary<string, string>
        {
            ["password"] = "S3cret-value!",
            ["community:default"] = "public",
            ["community:rw"] = "private",
        }), ConnectionHarness.Ctx, Ct);
        created.IsSuccess.ShouldBeTrue();
        (await h.Repository.ListAsync(Ct)).ShouldHaveSingleItem().Secrets.Keys.ShouldBe(["community:default", "community:rw", "password"], ignoreOrder: true);

        var refused = await h.Manager.CreateAsync(h.NewConnection(name: "Other", secrets: new Dictionary<string, string>
        {
            ["password"] = "S3cret-value!",
            ["community:"] = "x",
            ["other:rw"] = "y",
        }), ConnectionHarness.Ctx, Ct);
        refused.Error.FieldErrors!.Select(f => (f.Path, f.Code.Value)).ShouldBe(
            [("/secrets/community:", IntegrationErrors.SecretUnknown), ("/secrets/other:rw", IntegrationErrors.SecretUnknown)], ignoreOrder: true);
    }

    [Fact]
    public async Task IRT_U_029_Isolation_required_refused_in_process()
    {
        await using var h = new ConnectionHarness();
        h.Packages.Isolation = "isolatedRequired";

        var created = await h.Manager.CreateAsync(h.NewConnection(), ConnectionHarness.Ctx, Ct);

        created.Error.Code.Value.ShouldBe(IntegrationErrors.ConnectionIsolationRequired);
        created.Error.Kind.ShouldBe(ErrorKind.Validation);
    }

    [Fact]
    public async Task IRT_U_030_Isolated_and_remote_refused_in_M1()
    {
        await using var h = new ConnectionHarness();

        foreach (var mode in new[] { HostMode.Isolated, HostMode.Remote })
        {
            var created = await h.Manager.CreateAsync(h.NewConnection() with { HostMode = mode }, ConnectionHarness.Ctx, Ct);
            created.Error.Code.Value.ShouldBe(IntegrationErrors.HostUnavailable);
            created.Error.Kind.ShouldBe(ErrorKind.Unprocessable);
        }

        h.Manager.List().ShouldBeEmpty();
    }

    [Fact]
    public async Task IRT_U_031_Enabled_connections_start_at_Connections_phase_staggered()
    {
        await using var h = new ConnectionHarness();
        var a = await h.CreateAsync("A");
        var b = await h.CreateAsync("B");
        var c = await h.CreateAsync("C");
        var disabled = await h.CreateAsync("D", startNow: false);
        var t0 = h.Clock.GetUtcNow();
        h.States(a).ShouldBeEmpty("nothing starts before the Connections phase");

        await h.Manager.ActivateAsync(Ct);
        (await h.WaitForAsync(a, ConnectionState.Starting)).Since.ShouldBe(t0);

        // The clock moves to each start and stays there until it happened; running on would make a busy machine's start look late.
        await h.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        (await h.WaitForAsync(b, ConnectionState.Starting)).Since.ShouldBe(t0.AddMilliseconds(200));
        await h.RecordedAsync(c);
        h.States(c).ShouldBeEmpty("C is not due yet");
        await h.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        (await h.WaitForAsync(c, ConnectionState.Starting)).Since.ShouldBe(t0.AddMilliseconds(400));
        await Eventually.UntilAsync(() => h.Host.Created.Count >= 3, because: "the three connectors are created", ct: Ct);
        h.Manager.GetStatus(disabled).State.ShouldBe(ConnectionState.Disabled);
        h.Host.Created.Count.ShouldBe(3);
    }

    [Fact]
    public async Task IRT_U_032_Starting_to_Connected_on_health_report()
    {
        await using var h = new ConnectionHarness();
        h.Host.Configure = c => c.OnStart = (_, _) => ValueTask.CompletedTask;
        var id = await h.StartedAsync(ConnectionState.Starting);

        // The state is Starting before the host has created the connector.
        await Eventually.UntilAsync(() => h.Host.Created.Count == 1, because: "the connector is created", ct: Ct);
        var connector = h.Host.Created.Single();
        await Eventually.UntilAsync(() => connector.Context is not null, because: "the connector is initialised", ct: Ct);

        connector.Context.Health.Report(ConnectorStatus.Connecting);
        connector.Context.Health.Report(ConnectorStatus.Connected);

        var status = await h.WaitForAsync(id, ConnectionState.Connected);
        status.LastConnectedAt.ShouldBe(h.Clock.GetUtcNow());
        await h.RecordedAsync(id);
        h.States(id).ShouldBe([ConnectionState.Starting, ConnectionState.Connected], "Connecting while starting is not a transition");
    }

    [Fact]
    public async Task IRT_U_033_First_connect_triggers_describe_and_reconcile()
    {
        await using var h = new ConnectionHarness();

        var id = await h.StartedAsync();

        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "the first connect reconciles", ct: Ct);
        var (connection, report, options) = h.Registry.ReconciledSnapshot().Single();
        connection.ShouldBe(id);
        (options with { Progress = null }).ShouldBe(new ReconcileOptions(AutoImportNew: true, DefaultLocation: h.Registry.Root));
        report.IsComplete.ShouldBeTrue();
        report.Devices.ShouldHaveSingleItem().Type.ShouldBe(FakeTypes.Ref("ac.door", 1, 2, 0));
        h.Host.Created.Single().DescribeCalls.ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_034_Initialize_failure_faults_without_restart()
    {
        await using var h = new ConnectionHarness();
        h.Host.Configure = c => c.OnInitialize = _ => ValueTask.FromResult(Result.Failure(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/host")])));

        var id = await h.StartedAsync(ConnectionState.Faulted);

        var status = h.Manager.GetStatus(id);
        status.Reason!.Key.ShouldBe("irt.connection.initializeRefused");
        await h.AdvanceAsync(TimeSpan.FromHours(1));
        await Eventually.UntilAsync(() => h.Host.Released == 1, because: "the refused instance is released", ct: Ct);
        h.Host.Created.Count.ShouldBe(1, "no automatic restart");
        h.Host.Created.Single().StopCalls.ShouldBe(1, "an initialised instance is stopped");
        h.Logs.WithEventId(1852).ShouldHaveSingleItem();

        // A manual start retries.
        (await h.Manager.StartAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Starting, occurrence: 2);
    }

    [Fact]
    public async Task IRT_U_035_Exception_faults_and_restarts_with_back_off()
    {
        await using var h = new ConnectionHarness();
        h.Host.Configure = c => c.OnStart = (_, _) => throw new InvalidOperationException("connector crash");
        var id = await h.StartedAsync(ConnectionState.Faulted);

        // Delays 1, 2, 4… s, capped at Connections:MaxRestartBackoff (5 min); each restart is a new instance.
        TimeSpan[] expected = [.. Enumerable.Range(0, 10).Select(i => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, i), 300)))];
        for (var i = 0; i < expected.Length; i++)
        {
            var faultedAt = (await h.WaitForAsync(id, ConnectionState.Faulted, i + 1)).Since;

            // Faulted is published before the instance is torn down, and StopTimeout runs on the same clock: a jump of
            // the clock during the teardown would abandon the instance (IRT §7.3).
            await Eventually.UntilAsync(() => h.Host.Released == i + 1, because: $"crashed instance {i + 1} is torn down", ct: Ct);
            await h.AdvanceToAsync(faultedAt + expected[i] - TimeSpan.FromTicks(1));
            h.Host.Created.Count.ShouldBe(i + 1, $"restart {i + 1} not before {expected[i]}");
            await h.AdvanceAsync(TimeSpan.FromTicks(1));
            (await h.WaitForAsync(id, ConnectionState.Starting, i + 2)).Since.ShouldBe(faultedAt + expected[i]);
        }

        h.Manager.GetStatus(id).RestartCount.ShouldBe(expected.Length);
        h.Host.Created.Take(expected.Length).ShouldAllBe(c => c.Disposed, "every crashed instance is disposed");
        h.Logs.WithEventId(1850).Count().ShouldBeGreaterThanOrEqualTo(expected.Length);
    }

    [Fact]
    public async Task IRT_U_096_A_restart_waits_until_the_crashed_instance_is_disposed()
    {
        await using var h = new ConnectionHarness();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Host.Configure = c =>
        {
            c.OnStart = (_, _) => throw new InvalidOperationException("connector crash");
            c.OnStop = (_, _) => new ValueTask(stopped.Task);
        };
        var id = await h.StartedAsync(ConnectionState.Faulted);
        var first = h.Host.Created.Single();

        // The back-off (1 s) is over while the crashed instance is still stopping.
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        await Eventually.UntilAsync(() => h.Manager.GetStatus(id).RestartCount == 1, because: "the restart is due", ct: Ct);
        await h.Manager.Runtime(id)!.RecordedAsync();
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Faulted, "no new instance beside the old one");
        h.Host.Created.Count.ShouldBe(1);

        stopped.SetResult();
        await h.WaitForAsync(id, ConnectionState.Starting, occurrence: 2);
        first.Disposed.ShouldBeTrue("disposed before the next start");
    }

    [Fact]
    public async Task IRT_U_036_Reconnecting_faults_after_FaultAfter()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        var connector = h.Host.Created.Single();

        connector.Context.Health.Report(ConnectorStatus.Disconnected, ConnectorMessage.Of("lost"));
        var reconnecting = await h.WaitForAsync(id, ConnectionState.Reconnecting);
        reconnecting.Reason!.Key.ShouldBe("packages.vendor.acme.lost");
        await h.AdvanceAsync(h.Options.FaultAfter - TimeSpan.FromTicks(1));
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Reconnecting);
        await h.AdvanceAsync(TimeSpan.FromTicks(1));
        (await h.WaitForAsync(id, ConnectionState.Faulted)).Reason!.Key.ShouldBe("irt.connection.reconnectTimeout");

        // Display only: the same instance keeps trying and its report brings the connection back.
        connector.Context.Health.Report(ConnectorStatus.Connected);
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        h.Host.Created.Count.ShouldBe(1);

        // Disable while reconnecting: stopped once, Disabled, no restart.
        connector.Context.Health.Report(ConnectorStatus.Connecting);
        await h.WaitForAsync(id, ConnectionState.Reconnecting, occurrence: 2);
        (await h.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Disabled);
        connector.StopCalls.ShouldBe(1);
        await h.AdvanceAsync(h.Options.FaultAfter * 2);
        await h.RecordedAsync(id);
        h.States(id).ShouldBe([ConnectionState.Starting, ConnectionState.Connected, ConnectionState.Reconnecting, ConnectionState.Faulted,
            ConnectionState.Connected, ConnectionState.Reconnecting, ConnectionState.Stopping, ConnectionState.Disabled]);
    }

    [Fact]
    public async Task IRT_U_037_Settings_update_restarts_connection()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();

        var updated = await h.Manager.UpdateAsync(id, new ConnectionUpdate(Settings: ConnectionHarness.Json("""{ "host": "acme.local", "port": 8443 }""")),
            h.Manager.Get(id).Value.Version, ConnectionHarness.Ctx, Ct);

        updated.IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        var (first, second) = (h.Host.Created[0], h.Host.Created[1]);
        first.StopCalls.ShouldBe(1);
        first.Disposed.ShouldBeTrue();
        second.Context.Settings.GetProperty("port").GetInt32().ShouldBe(8443);
        await h.RecordedAsync(id);
        h.States(id).ShouldBe([ConnectionState.Starting, ConnectionState.Connected, ConnectionState.Stopping, ConnectionState.Configured,
            ConnectionState.Starting, ConnectionState.Connected]);

        // Reconfigured while connecting: the starting instance stops, one new instance gets the latest settings.
        var hold = new TaskCompletionSource();
        h.Host.Configure = c => c.OnStart = async (_, ct) => await hold.Task.WaitAsync(ct);
        (await h.Manager.RestartAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Starting, occurrence: 3);
        h.Host.Configure = _ => { };
        var stale = h.Manager.Get(id).Value.Version;
        (await h.Manager.UpdateAsync(id, new ConnectionUpdate(Settings: ConnectionHarness.Json("""{ "host": "b.local" }""")), stale, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();
        (await h.Manager.UpdateAsync(id, new ConnectionUpdate(Settings: ConnectionHarness.Json("""{ "host": "c.local" }""")), stale, ConnectionHarness.Ctx, Ct))
            .Error.Code.Value.ShouldBe("common.version.conflict", "a stale version is refused");
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 3);
        h.Host.Created.Count.ShouldBe(4);
        h.Host.Created[3].Context.Settings.GetProperty("host").GetString().ShouldBe("b.local");
        h.Host.Created[2].Disposed.ShouldBeTrue();
        hold.TrySetResult();
    }

    [Fact]
    public async Task IRT_U_038_Stop_timeout_abandons_instance()
    {
        await using var h = new ConnectionHarness();
        var never = new TaskCompletionSource();
        h.Host.Configure = c => c.OnStop = async (_, _) => await never.Task;
        var id = await h.StartedAsync();

        var stop = h.Manager.StopAsync(id, Ct);
        await h.WaitForAsync(id, ConnectionState.Stopping);
        stop.IsCompleted.ShouldBeFalse("the stop waits for the connector, at most 15 s");
        await h.AdvanceUntilAsync(() => stop.IsCompleted, TimeSpan.FromSeconds(1), "the stop gives up");

        (await stop).IsSuccess.ShouldBeTrue();
        var abandoned = h.Logs.WithEventId(1851).ShouldHaveSingleItem();
        abandoned.Level.ShouldBe(Microsoft.Extensions.Logging.LogLevel.Error);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Disabled);
        h.Host.Created.Single().Disposed.ShouldBeFalse("an abandoned instance is not disposed");
        h.Host.Released.ShouldBe(1);
        (await h.WaitForAsync(id, ConnectionState.Disabled)).Since.ShouldBeGreaterThanOrEqualTo(abandoned is null ? default : h.Clock.GetUtcNow() - TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task IRT_U_039_State_transitions_recorded()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();

        // Concurrent operations: serialised per connection, every transition recorded once and in order.
        var operations = Enumerable.Range(0, 20).Select(i => (i % 3) switch
        {
            0 => h.Manager.StopAsync(id, Ct),
            1 => h.Manager.StartAsync(id, Ct),
            _ => h.Manager.RestartAsync(id, Ct),
        }).ToList();
        await Task.WhenAll(operations);
        (await h.Manager.StartAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await Eventually.UntilAsync(() => h.Manager.GetStatus(id).State == ConnectionState.Connected, because: "the connection settles connected", ct: Ct);
        await h.Manager.Runtime(id)!.ShutdownAsync();
        await h.Manager.Runtime(id)!.StartAsync();
        await h.Manager.Runtime(id)!.ActivateAsync();
        await Eventually.UntilAsync(() => h.Manager.GetStatus(id).State == ConnectionState.Connected, because: "reconnected", ct: Ct);
        await h.RecordedAsync(id);

        var changed = h.Transitions(id);
        var events = await h.Repository.ListEventsAsync(id, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, Ct);
        var records = h.EventLog.Appended.Where(r => r.Record.Kind == "connection.state").ToList();
        events.Select(e => e.State).ShouldBe(changed.Select(c => c.Status.State));
        records.Select(r => r.Record.Body.GetProperty("state").GetString()).ShouldBe(changed.Select(c => ConnectionColumnsState(c.Status.State)));
        records.ShouldAllBe(r => r.Stream == LogStream.Sys && r.Record.Origin.Id == id.Value);
        changed.Zip(changed.Skip(1)).ShouldAllBe(p => p.First.Status.State == p.Second.Previous, "each transition starts where the previous one ended");
        changed.Zip(changed.Skip(1)).ShouldAllBe(p => p.First.Status.State != p.Second.Status.State || !Equals(p.First.Status.Reason, p.Second.Status.Reason));

        // Never two live instances: every instance but the last was stopped once and disposed.
        h.Host.Created.SkipLast(1).ShouldAllBe(c => c.Disposed && c.StopCalls == 1);
        h.Host.Created[^1].Disposed.ShouldBeFalse();
        h.Logs.WithEventId(1820).Count().ShouldBe(changed.Count);
    }

    [Fact]
    public async Task IRT_U_040_Faulted_or_stopped_connection_marks_root_servers_unknown()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var root = h.Registry.AddServer(id, "root");
        var child = h.Registry.AddServer(id, "sub", root.Id);
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);

        (await h.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();

        await Eventually.UntilAsync(() => h.Ingest.All.Count(o => o.Kind == ObservationKind.Health) >= 2, because: "Stopping and Disabled are reported", ct: Ct);
        var health = h.Ingest.All.Where(o => o.Kind == ObservationKind.Health).ToList();
        health.ShouldAllBe(o => o.Server == root.Id && o.Connection == id && o.Health!.Connectivity == Connectivity.Unknown);
        health.Select(o => o.Health!.Reason).ShouldBe(["irt.connection.stopping", "irt.connection.disabled"]);
        health.ShouldNotContain(o => o.Server == child.Id, "only root servers");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IRT_U_212_Root_servers_are_unknown_at_once_when_the_link_to_the_host_is_cut(bool hostCut)
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var root = h.Registry.AddServer(id, "root");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var connector = h.Host.Created.Single();

        connector.IsHostUnreachable = hostCut;
        connector.Context.Health.Report(ConnectorStatus.Disconnected);
        await h.WaitForAsync(id, ConnectionState.Reconnecting);
        connector.IsHostUnreachable = false;
        connector.Context.Health.Report(ConnectorStatus.Connected);
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        (await h.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();

        // What is recorded at the stop comes last, so everything before it is there. Without a cut the connector tells the health of its servers itself.
        await Eventually.UntilAsync(() => Health().LastOrDefault().Reason == "irt.connection.disabled", because: "the stop is recorded", ct: Ct);
        Health().Select(r => r.Connectivity).ShouldBe(hostCut
            ? [Connectivity.Unknown, Connectivity.Online, Connectivity.Unknown, Connectivity.Unknown]
            : [Connectivity.Unknown, Connectivity.Unknown]);

        List<(Connectivity Connectivity, string? Reason)> Health() =>
            [.. h.Ingest.All.Where(o => o.Kind == ObservationKind.Health && o.Server == root.Id).Select(o => (o.Health!.Connectivity, o.Health.Reason))];
    }

    [Fact]
    public async Task IRT_U_213_A_short_cut_of_the_link_ends_neither_a_fault_nor_an_outage_of_a_server()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var faulty = h.Registry.AddServer(id, "faulty");
        var offline = h.Registry.AddServer(id, "offline");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var connector = h.Host.Created.Single();
        connector.Context.Sink.ReportServerHealth("faulty", Connectivity.Online, ["batteryLow"]);
        connector.Context.Sink.ReportServerHealth("offline", Connectivity.Offline);
        await connector.Context.Sink.FlushAsync(Ct);

        connector.IsHostUnreachable = true;
        connector.Context.Health.Report(ConnectorStatus.Disconnected);
        await h.WaitForAsync(id, ConnectionState.Reconnecting);
        connector.IsHostUnreachable = false;
        connector.Context.Health.Report(ConnectorStatus.Connected);
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);

        await Eventually.UntilAsync(() => Of(offline.Id).Count == 2, because: "the health after the cut is reported", ct: Ct);
        Of(faulty.Id).Select(r => r.Connectivity).ShouldBe([Connectivity.Online, Connectivity.Unknown, Connectivity.Online]);
        Of(faulty.Id).ShouldAllBe(r => r.Faults.Count == 1 && r.Faults[0] == "batteryLow", "the connector does not say it again");
        Of(offline.Id).ShouldAllBe(r => r.Connectivity == Connectivity.Offline);

        List<HealthReport> Of(ServerId server) => [.. h.Ingest.All.Where(o => o.Kind == ObservationKind.Health && o.Server == server).Select(o => o.Health!)];
    }

    [Fact]
    public async Task IRT_U_215_A_host_that_dies_during_a_call_is_no_fault_of_the_connector()
    {
        await using var h = new ConnectionHarness();
        var dies = new TaskCompletionSource<InventorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Host.Configure = c =>
        {
            var describes = c.OnDescribe;
            c.OnDescribe = (self, ct) => Interlocked.Increment(ref calls) == 1 ? new ValueTask<InventorySnapshot>(dies.Task) : describes(self, ct);
        };
        var id = await h.CreateAsync();
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        await Eventually.UntilAsync(() => Volatile.Read(ref calls) == 1, because: "the inventory is asked for", ct: Ct);

        dies.SetException(new HostLinkException());
        var connector = h.Host.Created.Single();
        connector.Context.Health.Report(ConnectorStatus.Disconnected);
        await h.WaitForAsync(id, ConnectionState.Reconnecting);
        connector.Context.Health.Report(ConnectorStatus.Connected);
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);

        // The inventory is asked for again, of the same instance.
        await h.AdvanceUntilAsync(() => Volatile.Read(ref calls) == 2, TimeSpan.FromSeconds(5), "the inventory is asked for again");
        h.Host.Created.Count.ShouldBe(1);
        h.Logs.WithEventId(1850).ShouldBeEmpty();
    }

    [Fact]
    public async Task IRT_U_219_A_refresh_that_the_host_did_not_answer_is_asked_for_again()
    {
        await using var h = new ConnectionHarness();
        var connector = new RefreshingConnector { Unanswered = 2 };
        h.Host.Factory = () => connector;
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => connector.Refreshes == 1, because: "the first state is read", ct: Ct);

        // The link hiccups: no word of it from the connector or its host. The second try finds it down still.
        await h.AdvanceUntilAsync(() => connector.Refreshes == 3, TimeSpan.FromSeconds(5), "the state is read again");
        await h.AdvanceAsync(TimeSpan.FromMinutes(2));
        await h.SettledAsync();

        connector.Refreshes.ShouldBe(3, "answered: not asked again");
        h.States(id)[^1].ShouldBe(ConnectionState.Connected);
        h.Host.Created.Count.ShouldBe(1);
        h.Logs.WithEventId(1850).ShouldBeEmpty();
    }

    private sealed class RefreshingConnector : FakeConnector, IStateRefresh
    {
        private int _refreshes;

        public int Unanswered { get; init; }

        public int Refreshes => Volatile.Read(ref _refreshes);

        public ValueTask RefreshAsync(RefreshScope scope, CancellationToken ct) =>
            Interlocked.Increment(ref _refreshes) <= Unanswered ? throw new HostLinkException() : ValueTask.CompletedTask;
    }

    [Fact]
    public async Task IRT_U_041_Watchdog_hung_command_restarts_connection()
    {
        await using var h = new ConnectionHarness();
        var hung = new TaskCompletionSource<ConnectorCommandResult>();
        h.Host.Configure = c => c.OnExecute = (_, _) => new ValueTask<ConnectorCommandResult>(hung.Task);
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var deadline = h.Clock.GetUtcNow().AddSeconds(10);

        var execute = h.Manager.ExecuteAsync(id, Command("d1", deadline), Ct).AsTask();
        await h.AdvanceUntilAsync(() => execute.IsCompleted, TimeSpan.FromSeconds(1), "the caller gets its answer at the deadline");
        (await execute).Failure.ShouldBe(FailureCategory.Timeout);
        h.Logs.WithEventId(1860).ShouldBeEmpty("not hung before deadline + 30 s");

        await h.AdvanceUntilAsync(() => h.Logs.WithEventId(1860).Any(), TimeSpan.FromSeconds(5), "the watchdog finds the hung call");
        h.Clock.GetUtcNow().ShouldBeGreaterThan(deadline + TimeSpan.FromSeconds(30));
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        h.Host.Created.Count.ShouldBe(2);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected);
        hung.TrySetResult(ConnectorCommandResult.Succeeded());
    }

    [Fact]
    public async Task IRT_U_042_Watchdog_silent_connector_warns_only()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "connected", ct: Ct);

        // Each check of the watchdog ends before the clock moves on: it measures the silence when it runs.
        for (var silent = TimeSpan.Zero; !h.Logs.WithEventId(1862).Any() && silent <= h.Options.SilenceTimeout + h.Options.WatchdogInterval; silent += h.Options.WatchdogInterval)
        {
            await h.AdvanceAsync(h.Options.WatchdogInterval);
            await h.RecordedAsync(id);
        }

        var silence = (TimeSpan)h.Logs.WithEventId(1862).Single().Properties["Silence"]!;
        silence.ShouldBeGreaterThanOrEqualTo(h.Options.SilenceTimeout);
        silence.ShouldBeLessThan(h.Options.SilenceTimeout + h.Options.WatchdogInterval + TimeSpan.FromSeconds(1));
        await h.AdvanceAsync(TimeSpan.FromMinutes(10));
        await h.RecordedAsync(id);
        h.Logs.WithEventId(1862).Count().ShouldBe(1, "a warning once per silence");
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected);
        h.Host.Created.Count.ShouldBe(1, "a warning only: no restart");
    }

    [Fact]
    public async Task IRT_U_043_Flooding_signal_reports_root_server_fault()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var root = h.Registry.AddServer(id, "root");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var connector = h.Host.Created.Single();
        connector.Context.Sink.ReportServerHealth("root", Connectivity.Degraded);
        await connector.Context.Sink.FlushAsync(Ct);

        ((Pipeline.Contracts.IIngestFloodingListener)h.Manager).OnFloodingChanged(id, flooding: true, pending: 100_000);

        await Eventually.UntilAsync(() => h.Ingest.All.Any(o => o.Health?.Faults.Contains("flooding") == true), because: "the fault is reported", ct: Ct);
        var flooding = h.Ingest.All.Last(o => o.Health?.Faults.Contains("flooding") == true);
        flooding.Server.ShouldBe(root.Id);
        flooding.Health!.Connectivity.ShouldBe(Connectivity.Degraded, "the connector's last connectivity is kept");
        await Eventually.UntilAsync(() => h.Manager.GetStatus(id).Reason?.Key == "irt.connection.flooding", because: "the status says why", ct: Ct);
        connector.Context.Sink.ReportServerHealth("root", Connectivity.Online, ["batteryLow"]);
        await connector.Context.Sink.FlushAsync(Ct);
        h.Ingest.All[^1].Health!.Faults.ShouldBe(["batteryLow", "flooding"], "the connector's reports carry the fault while flooding");

        ((Pipeline.Contracts.IIngestFloodingListener)h.Manager).OnFloodingChanged(id, flooding: false, pending: 0);
        await Eventually.UntilAsync(() => h.Manager.GetStatus(id).Reason is null, because: "cleared", ct: Ct);
        await Eventually.UntilAsync(() => h.Ingest.All[^1].Health is { Faults.Count: 0 }, because: "the fault is cleared", ct: Ct);
        h.Logs.WithEventId(1863).Count().ShouldBe(2);
    }

    [Fact]
    public async Task IRT_U_186_The_status_says_that_a_connector_is_silent_until_something_comes()
    {
        await using var h = new ConnectionHarness();
        h.Host.Limits = new ConnectorLimitsDoc(SilenceTimeout: TimeSpan.FromMinutes(2));
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "connected", ct: Ct);
        var sink = h.Host.Created.Single().Context.Sink;
        bool Silent() => h.Manager.GetStatus(id).Silent;

        await h.AdvanceAsync(TimeSpan.FromSeconds(119));
        Silent().ShouldBeFalse("the limit of the connector type");
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        Silent().ShouldBeTrue();

        sink.ReportServerHealth("root", Connectivity.Online);
        Silent().ShouldBeFalse("at once, not only at the next check");

        // What it says of a device that nobody imported does not go on, but it is not silent.
        await h.AdvanceAsync(TimeSpan.FromMinutes(3));
        Silent().ShouldBeTrue();
        await Eventually.UntilAsync(() =>
        {
            sink.ReportProperty(new DeviceKey("root", "nobody"), "doorPosition.position", WpValue.Bool(true));
            return h.Manager.GetStatus(id).Counters.UnknownDevices > 0;
        }, because: "unknown", ct: Ct);
        await h.AdvanceAsync(TimeSpan.FromMinutes(3));
        Silent().ShouldBeTrue();
        sink.ReportProperty(new DeviceKey("root", "nobody"), "doorPosition.position", WpValue.Bool(true));
        Silent().ShouldBeFalse();

        // One that does not run is not silent: its state says what is wrong.
        await h.AdvanceAsync(TimeSpan.FromMinutes(3));
        Silent().ShouldBeTrue();
        (await h.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        Silent().ShouldBeFalse();
    }

    [Fact]
    public async Task IRT_U_192_A_connector_that_says_again_that_it_is_connected_is_not_silent_and_nothing_is_recorded()
    {
        await using var h = new ConnectionHarness();
        h.Host.Limits = new ConnectorLimitsDoc(SilenceTimeout: TimeSpan.FromMinutes(2));
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "connected", ct: Ct);
        var health = h.Host.Created.Single().Context.Health;
        var transitions = h.Transitions(id).Count;
        var records = h.EventLog.Appended.Count;

        for (var minute = 0; minute < 10; minute++)
        {
            await h.AdvanceAsync(TimeSpan.FromMinutes(1));
            health.Report(Watchpoint.Integration.Abstractions.Context.ConnectionStatus.Connected);
            await Eventually.UntilAsync(() => !h.Manager.GetStatus(id).Silent, because: "a sign of life", ct: Ct);
        }

        h.Transitions(id).Count.ShouldBe(transitions);
        h.EventLog.Appended.Count.ShouldBe(records);

        await h.AdvanceAsync(TimeSpan.FromMinutes(2));
        h.Manager.GetStatus(id).Silent.ShouldBeTrue("the connector hangs");
    }

    [Fact]
    public async Task IRT_U_187_The_status_says_that_a_connection_floods_whatever_its_reason_is()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();

        h.Manager.OnFloodingChanged(id, flooding: true, pending: 100_000);
        await Eventually.UntilAsync(() => h.Manager.GetStatus(id).Flooding, because: "flooding", ct: Ct);

        // The next state has a reason of its own; what waits in the ingest is still too much.
        h.Host.Created.Single().Context.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Disconnected, ConnectorMessage.Of("lost"));
        await h.WaitForAsync(id, ConnectionState.Reconnecting);
        var status = h.Manager.GetStatus(id);
        status.Reason!.Key.ShouldNotBe("irt.connection.flooding");
        status.Flooding.ShouldBeTrue();

        h.Manager.OnFloodingChanged(id, flooding: false, pending: 0);
        await Eventually.UntilAsync(() => !h.Manager.GetStatus(id).Flooding, because: "over", ct: Ct);
    }

    [Fact]
    public async Task IRT_U_080_Restarting_reports_the_root_server_available_again()
    {
        // A connector that never reports its own per-server health (the simulator package is one) relies entirely
        // on this: stopping a connection marks its root servers' connectivity Unknown (STA §6.1), and without a
        // symmetric report on reconnect, IsServerChainUnavailable would classify them - and every device hosted on
        // them - as unavailable forever after the first stop, never recovering even once truly reconnected.
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var root = h.Registry.AddServer(id, "root");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);

        int OnlineReports() => h.Ingest.All.Count(o => o.Server == root.Id && o.Health?.Connectivity == Connectivity.Online);
        var before = OnlineReports();

        (await h.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Disabled);
        await Eventually.UntilAsync(() => h.Ingest.All.Any(o => o.Server == root.Id && o.Health?.Connectivity == Connectivity.Unknown),
            because: "the stop marks the root server unknown", ct: Ct);

        (await h.Manager.StartAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);

        await Eventually.UntilAsync(() => OnlineReports() > before,
            because: "reconnecting reports the root server available again, clearing Unknown", ct: Ct);
    }

    [Fact]
    public async Task IRT_U_044_Describe_interval_triggers_rediscovery()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        var connector = h.Host.Created.Single();
        await Eventually.UntilAsync(() => connector.DescribeCalls == 1, because: "first connect", ct: Ct);

        await h.AdvanceAsync(Connection.DefaultDescribeInterval - h.Options.WatchdogInterval);
        connector.DescribeCalls.ShouldBe(1);
        await h.AdvanceUntilAsync(() => connector.DescribeCalls == 2, h.Options.WatchdogInterval, "rediscovery after the interval");

        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 2, because: "reconciled again", ct: Ct);
        h.Registry.ReconciledSnapshot().ShouldAllBe(r => r.Connection == id);

        // A reconnect within the interval does not describe again.
        connector.Context.Health.Report(ConnectorStatus.Disconnected);
        connector.Context.Health.Report(ConnectorStatus.Connected);
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        connector.DescribeCalls.ShouldBe(2);
    }

    [Fact]
    public async Task IRT_U_045_ReportInventoryChanged_triggers_reconcile_with_partial_flag()
    {
        await using var h = new ConnectionHarness();
        await h.StartedAsync();
        var connector = h.Host.Created.Single();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "first connect", ct: Ct);

        connector.Context.Sink.ReportInventoryChanged(FakeConnector.Inventory(complete: false));

        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 2, because: "the change is reconciled", ct: Ct);
        h.Registry.ReconciledSnapshot()[1].Report.IsComplete.ShouldBeFalse();
        connector.DescribeCalls.ShouldBe(1, "the reported snapshot is used as is");
    }

    [Fact]
    public async Task IRT_U_046_Unknown_type_in_inventory_warns_and_skips_item()
    {
        await using var h = new ConnectionHarness();
        var coordinator = new InventoryCoordinator(h.Registry, h.Types, Microsoft.Extensions.Logging.LoggerFactoryExtensions.CreateLogger<InventoryCoordinator>(h.Loggers));
        var id = ConnectionId.New();
        var attributes = new Dictionary<string, WpValue> { ["model"] = WpValue.String("X1") };
        var snapshot = new InventorySnapshot(
            [new InventoryServerItem("root", null, "acme.server", "1.0.0", "Acme", attributes)],
            [
                new InventoryDeviceItem("d1", "root", null, "ac.door", "1.0", "Door 1", attributes, ["doorLock"], [new InventoryLinkItem("controls", "d2", "root")]),
                new InventoryDeviceItem("d2", "root", "d1", "x.unknown", "1.0", "Thing", attributes, [], []),
                new InventoryDeviceItem("d3", "root", null, "ac.door", "1", "Door 3", attributes, ["Not An Id"], []),
            ],
            IsComplete: true);

        var mapped = coordinator.Map(id, snapshot).Value;

        // Mapping per IRT §7.4: ids, vendor fields, links copied; type resolved with MOD; capabilities parsed.
        var server = mapped.Report.Servers.ShouldHaveSingleItem();
        server.ShouldBe(new InventoryServer("root", null, FakeTypes.Ref("acme.server", 1, 0, 0), "Acme", attributes));
        var device = mapped.Report.Devices.ShouldHaveSingleItem();
        device.NativeId.ShouldBe("d1");
        device.ServerNativeId.ShouldBe("root");
        device.Type.ShouldBe(FakeTypes.Ref("ac.door", 1, 2, 0), "\"1.0\" resolves to the latest 1.x");
        device.VendorName.ShouldBe("Door 1");
        device.VendorAttributes.ShouldBe(attributes);
        device.UnsupportedOptionalCapabilities.ShouldBe(new HashSet<CapabilityId> { CapabilityId.FromTrusted("doorLock") });
        device.Links.ShouldBe([new InventoryLink("controls", "d2", "root")]);

        // Unknown type and invalid capability id: skipped with a warning; the report becomes partial (no orphaning).
        mapped.Warnings.Select(w => (w.Code, w.NativeId)).ShouldBe([(IntegrationErrors.InventoryTypeUnknown, "d2"), (IntegrationErrors.InventoryTypeUnknown, "d3")]);
        mapped.Report.IsComplete.ShouldBeFalse();
        h.Logs.WithEventId(1832).Count().ShouldBe(2);

        var reconciled = await coordinator.ReconcileAsync(TestConnection(id, h.Registry.Root), snapshot, progress: null, Ct);
        reconciled.Value.Warnings.Select(w => w.NativeId).ShouldBe(["d2", "d3"]);
        h.Registry.ReconciledSnapshot().Single().Report.IsComplete.ShouldBeFalse();
    }

    [Fact]
    public async Task IRT_U_047_Device_map_excludes_disabled_and_orphaned_devices_and_raises_Changed_on_import()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "d1");
        h.Registry.AddDevice(server, "d2", enabled: false);
        h.Registry.AddDevice(server, "d3", orphaned: true);
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var devices = h.Host.Created.Single().Context.Devices;
        devices.All.Select(d => d.Key.NativeId).ShouldBe(["d1"]);
        devices.TryGet(new DeviceKey("root", "d2"), out _).ShouldBeFalse();
        var changes = new List<DeviceMapChangedEventArgsSnapshot>();
        devices.Changed += (_, e) =>
        {
            lock (changes)
            {
                changes.Add(new([.. e.Added.Select(a => a.Key.NativeId)], [.. e.Removed.Select(r => r.NativeId)]));
            }
        };

        var imported = h.Registry.AddDevice(server, "d4");
        h.Registry.RaiseDevicesChanged(imported);

        await Eventually.UntilAsync(() => changes.Count == 1, because: "the import is pushed to the connector", ct: Ct);
        changes.Single().ShouldBe(new DeviceMapChangedEventArgsSnapshot(["d4"], []));
        devices.All.Select(d => d.Key.NativeId).Order().ShouldBe(["d1", "d4"]);
        devices.TryGet(new DeviceKey("root", "d4"), out var handle).ShouldBeTrue();
        handle!.TypeId.ShouldBe("ac.door");
    }

    [Fact]
    public async Task IRT_U_195_A_running_connector_knows_a_device_is_switched_off_when_that_is_saved()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        var door = h.Registry.AddDevice(server, "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var devices = h.Host.Created.Single().Context.Devices;
        devices.Disabled.ShouldBeEmpty();

        h.Registry.SwitchDevice(door, enabled: false);
        await Eventually.UntilAsync(() => devices.Disabled.Contains(new DeviceKey("root", "d1")), because: "it is off", ct: Ct);
        devices.All.ShouldBeEmpty();

        h.Registry.SwitchDevice(door, enabled: true);
        await Eventually.UntilAsync(() => devices.Disabled.Count == 0 && devices.All.Count == 1, because: "it is on again", ct: Ct);
        h.Host.Created.Count.ShouldBe(1, "the connector was not started again");
    }

    [Fact]
    public async Task IRT_U_153_A_long_import_ends_when_the_connection_stops_and_goes_on_after_the_next_start()
    {
        await using var h = new ConnectionHarness();
        h.Registry.Reconciling = (_, ct) => new TaskCompletionSource<Error?>().Task.WaitAsync(ct);
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "the import runs", ct: Ct);

        (await h.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Disabled);
        await h.SettledAsync();
        h.Logs.Entries.ShouldAllBe(e => e.Level < LogLevel.Warning, "a stop during an import is not a fault");
        h.Registry.Reconciling = null;
        (await h.Manager.StartAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);

        await h.AdvanceUntilAsync(() => h.Registry.ReconciledSnapshot().Count == 2, h.Options.WatchdogInterval, "what was cut off is not left for the describe interval");
    }

    [Fact]
    public async Task IRT_U_154_During_the_first_import_the_devices_that_are_in_work_and_the_others_are_waited_for()
    {
        await using var h = new ConnectionHarness();
        var imported = new TaskCompletionSource<Error?>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Registry.Reconciling = (_, ct) => imported.Task.WaitAsync(ct);
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "the import runs", ct: Ct);
        int Accepted()
        {
            h.Clock.Advance(TimeSpan.FromMilliseconds(20)); // the sink gathers reports for a moment
            return h.Ingest.Batches.SelectMany(b => b).Count(o => o.Kind == ObservationKind.Event);
        }

        var context = h.Host.Created.Single().Context;
        context.Sink.ReportEvent(new DeviceKey("root", "d1"), "doorPosition.forced");
        context.Sink.ReportEvent(new DeviceKey("root", "d2"), "doorPosition.forced");

        // The first part is in.
        var server = h.Registry.AddServer(id, "root");
        h.Registry.RaiseDevicesChanged(h.Registry.AddDevice(server, "d1"));
        await Eventually.UntilAsync(() => Accepted() == 1, because: "the event of the imported device goes on", ct: Ct);

        // The second one takes longer than an unknown device is waited for.
        h.Clock.Advance(h.Options.UnknownDeviceHold * 3);
        h.Manager.GetStatus(id).Counters.UnknownDevices.ShouldBe(0);
        h.Registry.AddDevice(server, "d2");
        imported.SetResult(null);
        await Eventually.UntilAsync(() => Accepted() == 2, because: "the event was kept", ct: Ct);
        h.Manager.GetStatus(id).Counters.UnknownDevices.ShouldBe(0);
    }

    [Fact]
    public async Task IRT_U_155_Rediscovery_goes_on_when_the_person_who_asked_leaves()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "first connect", ct: Ct);
        var token = CancellationToken.None;
        var imported = new TaskCompletionSource<Error?>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Registry.Reconciling = (_, ct) =>
        {
            token = ct;
            return imported.Task.WaitAsync(ct);
        };
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var asked = h.Manager.DescribeAndReconcileAsync(id, request.Token);
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 2, because: "the import runs", ct: Ct);
        await request.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => asked);
        token.IsCancellationRequested.ShouldBeFalse();
        imported.SetResult(null);
    }

    [Fact]
    public async Task IRT_U_159_The_status_says_what_the_registry_refused_until_nothing_is_refused_any_more()
    {
        await using var h = new ConnectionHarness();
        InventoryLeftOut Refused(int count) => new(count, 2, [new InventoryRefusal("d-7", "Odd one", RegistryErrors.DeviceParentInvalid("typeNotAllowed"))]);
        h.Registry.LeftOut = Refused(1);
        var id = await h.StartedAsync();
        ConnectionInventory? Inventory() => h.Manager.GetStatus(id).Inventory;
        await Eventually.UntilAsync(() => Inventory() is { Run: null, Failure: null }, because: "the import ended", ct: Ct);
        Inventory()!.LeftOut.ShouldBe(h.Registry.LeftOut);

        // A failure says nothing about what it did not come to; one that found some before it failed does.
        h.Registry.Reconciling = (_, _) => Task.FromResult<Error?>(RegistryErrors.WriteBusy());
        await h.Manager.DescribeAndReconcileAsync(id, Ct);
        (Inventory()!.Failure is not null, Inventory()!.LeftOut).ShouldBe((true, h.Registry.LeftOut));
        var more = Refused(100);
        h.Registry.Reconciling = (_, _) =>
        {
            h.Registry.ReconciledSnapshot()[^1].Options.Progress!.Report(new InventoryProgress(500, 1_000, 0, 0) { LeftOut = more });
            return Task.FromResult<Error?>(RegistryErrors.ReconcileTooManyRefused(100, "d-7"));
        };
        await h.Manager.DescribeAndReconcileAsync(id, Ct);
        Inventory()!.LeftOut.ShouldBe(more);

        h.Registry.Reconciling = null;
        h.Registry.LeftOut = null;
        await h.Manager.DescribeAndReconcileAsync(id, Ct);
        Inventory().ShouldBeNull();
    }

    [Fact]
    public async Task IRT_U_158_An_inventory_with_too_many_refused_items_is_read_again_at_the_usual_interval_only()
    {
        await using var h = new ConnectionHarness();
        h.Registry.Reconciling = (_, _) => Task.FromResult<Error?>(RegistryErrors.ReconcileTooManyRefused(100, "d-1"));
        await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "first connect", ct: Ct);

        for (var i = 0; i < 30; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(10));
            await h.SettledAsync();
        }

        h.Registry.ReconciledSnapshot().Count.ShouldBe(1, "the same report ends at the same place");
        await h.AdvanceUntilAsync(() => h.Registry.ReconciledSnapshot().Count == 2, TimeSpan.FromMinutes(1), "the usual interval");
    }

    [Fact]
    public async Task IRT_U_156_The_status_says_how_far_the_inventory_is_and_why_it_failed()
    {
        await using var h = new ConnectionHarness();
        var first = new TaskCompletionSource<Error?>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Registry.Reconciling = (_, ct) => first.Task.WaitAsync(ct);
        var id = await h.StartedAsync();
        ConnectionInventory? Inventory() => h.Manager.GetStatus(id).Inventory;
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "the import runs", ct: Ct);

        var began = Inventory().ShouldNotBeNull();
        began.Run.ShouldNotBeNull().Progress.ShouldBeNull("nothing is known of how far it is");
        began.Failure.ShouldBeNull();
        h.Registry.ReconciledSnapshot()[0].Options.Progress.ShouldNotBeNull().Report(new InventoryProgress(2_000, 20_000, 0, 10));
        Inventory()!.Run!.Progress.ShouldBe(new InventoryProgress(2_000, 20_000, 0, 10));

        first.SetResult(Error.Create(ErrorKind.Validation, "registry.device.parent_invalid", ("reason", "typeNotAllowed")));
        await Eventually.UntilAsync(() => Inventory() is { Run: null }, because: "it ended", ct: Ct);
        var failure = Inventory()!.Failure.ShouldNotBeNull();
        failure.Reason.Key.ShouldBe("errors.registry.device.parent_invalid");
        failure.Reason.Args["reason"].ShouldBe("typeNotAllowed");

        // The reason stays while the next one runs, and goes when that succeeds.
        ConnectionInventory? during = null;
        h.Registry.Reconciling = (_, _) =>
        {
            during = Inventory();
            return Task.FromResult<Error?>(null);
        };
        await h.AdvanceUntilAsync(() => h.Registry.ReconciledSnapshot().Count == 2, h.Options.WatchdogInterval, "it is tried again");
        during.ShouldNotBeNull().Run.ShouldNotBeNull();
        during.Failure.ShouldBe(failure);
        Inventory().ShouldBeNull("all is in");
    }

    [Fact]
    public async Task IRT_U_157_An_inventory_that_ends_with_its_connection_did_not_fail()
    {
        await using var h = new ConnectionHarness();
        h.Registry.Reconciling = (_, ct) => new TaskCompletionSource<Error?>().Task.WaitAsync(ct);
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "the import runs", ct: Ct);
        h.Manager.GetStatus(id).Inventory.ShouldNotBeNull();

        (await h.Manager.StopAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Disabled);

        await Eventually.UntilAsync(() => h.Manager.GetStatus(id).Inventory is null, because: "nothing runs and nothing failed", ct: Ct);
    }

    [Fact]
    public async Task IRT_U_126_A_slow_reload_of_the_device_map_does_not_undo_a_newer_one()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        var first = h.Registry.AddDevice(server, "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var devices = h.Host.Created.Single().Context.Devices;
        await Eventually.UntilAsync(() => ((Watchpoint.Integrations.Internal.Context.DeviceMap)devices).Ready, because: "the map is loaded after the connect", ct: Ct);
        using var newerRead = new ManualResetEventSlim();
        var loads = 0;
        var overlapped = false;
        h.Registry.OnQueried = () =>
        {
            if (Interlocked.Increment(ref loads) == 1)
            {
                // The first reload has read the registry and is slow to swap the map; it ends early only when a second one runs beside it.
                overlapped = newerRead.Wait(TimeSpan.FromMilliseconds(500));
            }
            else
            {
                newerRead.Set();
            }
        };

        h.Registry.RaiseDevicesChanged(first);
        await Eventually.UntilAsync(() => Volatile.Read(ref loads) == 1, because: "the first reload runs", ct: Ct);
        h.Registry.RaiseDevicesChanged(h.Registry.AddDevice(server, "d2"));

        await Eventually.UntilAsync(() => Volatile.Read(ref loads) >= 2 && devices.All.Count == 2, because: "the new device is in the map", ct: Ct);
        overlapped.ShouldBeFalse("a reload that read the registry earlier must not swap its map in after a newer one");
    }

    [Fact]
    public async Task IRT_U_126_A_reload_that_fails_does_not_block_the_next_one()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        var first = h.Registry.AddDevice(server, "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var devices = h.Host.Created.Single().Context.Devices;
        await Eventually.UntilAsync(() => ((Watchpoint.Integrations.Internal.Context.DeviceMap)devices).Ready, because: "the map is loaded after the connect", ct: Ct);
        h.Registry.OnQueried = () => throw new InvalidOperationException("registry away");
        h.Registry.RaiseDevicesChanged(first);
        await Eventually.UntilAsync(() => h.Logs.WithEventId(1833).Any(), because: "the failed reload is logged", ct: Ct);

        h.Registry.OnQueried = null;
        h.Registry.RaiseDevicesChanged(h.Registry.AddDevice(server, "d2"));

        await Eventually.UntilAsync(() => devices.All.Count == 2, because: "the next reload runs", ct: Ct);
    }

    [Fact]
    public async Task IRT_U_190_A_command_for_a_device_that_was_just_imported_reaches_the_connector()
    {
        await using var h = new ConnectionHarness();
        var given = new System.Collections.Concurrent.ConcurrentQueue<string>();
        h.Host.Configure = c => c.OnExecute = (command, _) =>
        {
            given.Enqueue(command.Target.Key.NativeId);
            return ValueTask.FromResult(ConnectorCommandResult.Succeeded());
        };
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var devices = (Watchpoint.Integrations.Internal.Context.DeviceMap)h.Host.Created.Single().Context.Devices;
        await Eventually.UntilAsync(() => devices.Ready, because: "the map is loaded after the connect", ct: Ct);

        // The registry has the device, so a person can send it a command; the connection has not heard of it yet.
        h.Registry.AddDevice(server, "d2");
        devices.All.Count.ShouldBe(1);
        (await h.Manager.ExecuteAsync(id, Command("d2", h.Clock.GetUtcNow().AddSeconds(5)), Ct)).Outcome.ShouldBe(CommandOutcome.Succeeded);
        devices.All.Count.ShouldBe(2, "the connector knows the device before it gets the command");

        // The same for several at once.
        h.Registry.AddDevice(server, "d3");
        h.Registry.AddDevice(server, "d4");
        (await h.Manager.ExecuteBatchAsync(id, [Command("d3", h.Clock.GetUtcNow().AddSeconds(5)), Command("d4", h.Clock.GetUtcNow().AddSeconds(5))], Ct))
            .ShouldAllBe(r => r.Outcome == CommandOutcome.Succeeded);
        given.ShouldBe(["d2", "d3", "d4"]);
    }

    [Fact]
    public async Task IRT_U_189_Many_commands_for_new_devices_share_a_reload_of_the_device_map()
    {
        await using var h = new ConnectionHarness();
        h.Host.Configure = c => c.OnExecute = (_, _) => ValueTask.FromResult(ConnectorCommandResult.Succeeded());
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var devices = (Watchpoint.Integrations.Internal.Context.DeviceMap)h.Host.Created.Single().Context.Devices;
        await Eventually.UntilAsync(() => devices.Ready, because: "the map is loaded after the connect", ct: Ct);

        using var go = new ManualResetEventSlim();
        var reads = 0;
        h.Registry.OnQueried = () =>
        {
            Interlocked.Increment(ref reads);
            go.Wait(Ct);
        };
        for (var i = 0; i < 50; i++)
        {
            h.Registry.AddDevice(server, "n" + i);
        }

        // All of them ask while the first reload reads.
        var commands = Enumerable.Range(0, 50).Select(i => h.Manager.ExecuteAsync(id, Command("n" + i, h.Clock.GetUtcNow().AddSeconds(5)), Ct).AsTask()).ToList();
        go.Set();

        (await Task.WhenAll(commands)).ShouldAllBe(r => r.Outcome == CommandOutcome.Succeeded);
        reads.ShouldBeLessThanOrEqualTo(2, "the reload that ran, and one for those who asked during it");
    }

    [Fact]
    public async Task IRT_U_191_A_command_for_a_device_that_is_not_to_be_had_fails_at_once_and_reads_no_devices()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "off", enabled: false);
        h.Registry.AddDevice(server, "orphan", orphaned: true);
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var devices = (Watchpoint.Integrations.Internal.Context.DeviceMap)h.Host.Created.Single().Context.Devices;
        await Eventually.UntilAsync(() => devices.Ready, because: "the map is loaded after the connect", ct: Ct);
        var reads = 0;
        h.Registry.OnQueried = () => Interlocked.Increment(ref reads);

        foreach (var device in new[] { "off", "orphan", "nowhere" })
        {
            (await h.Manager.ExecuteAsync(id, Command(device, h.Clock.GetUtcNow().AddSeconds(5)), Ct)).Failure.ShouldBe(FailureCategory.InvalidState, device);
        }

        reads.ShouldBe(0);
    }

    [Fact]
    public async Task IRT_U_188_A_command_whose_device_map_fails_to_reload_or_is_slow_ends_as_not_sent()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var devices = (Watchpoint.Integrations.Internal.Context.DeviceMap)h.Host.Created.Single().Context.Devices;
        await Eventually.UntilAsync(() => devices.Ready, because: "the map is loaded after the connect", ct: Ct);

        h.Registry.AddDevice(server, "d2");
        h.Registry.OnQueried = () => throw new InvalidOperationException("registry away");
        (await h.Manager.ExecuteAsync(id, Command("d2", h.Clock.GetUtcNow().AddSeconds(5)), Ct)).Failure.ShouldBe(FailureCategory.InvalidState, "the reload failed, the device is still unknown");

        using var slow = new ManualResetEventSlim();
        var reading = 0;
        h.Registry.OnQueried = () =>
        {
            Volatile.Write(ref reading, 1);
            slow.Wait(Ct);
        };
        var waiting = h.Manager.ExecuteAsync(id, Command("d2", h.Clock.GetUtcNow().AddSeconds(5)), Ct).AsTask();
        await Eventually.UntilAsync(() => Volatile.Read(ref reading) == 1, because: "the reload reads", ct: Ct);
        h.Clock.Advance(TimeSpan.FromSeconds(2));
        waiting.IsCompleted.ShouldBeFalse("it still waits");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var late = await waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct); // 2 s before the deadline
        slow.Set();
        (late.Failure, late.Message!.Key).ShouldBe((FailureCategory.InvalidState, CommandNotDone.NotImported), "not a timeout: that would say that nobody knows what became of it");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IRT_U_193_A_node_that_stops_lets_a_command_under_way_end_for_five_seconds_and_takes_no_other(bool answers)
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "root"), "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var given = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<ConnectorCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Host.Created[^1].OnExecute = async (_, ct) =>
        {
            given.TrySetResult();
            return await answer.Task.WaitAsync(ct);
        };
        Task<ConnectorCommandResult> Send() => h.Manager.ExecuteAsync(id, Command("d1", h.Clock.GetUtcNow().AddSeconds(30)), Ct).AsTask();
        var command = Send();
        await given.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var stopping = h.Manager.StopAllAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Stopping);
        (await Send()).Message!.Key.ShouldBe(CommandNotDone.NotGiven, "the next node or the next start sends it");
        command.IsCompleted.ShouldBeFalse();
        if (answers)
        {
            answer.SetResult(ConnectorCommandResult.Succeeded());
            (await command.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Outcome.ShouldBe(CommandOutcome.Succeeded);
        }
        else
        {
            var began = h.Clock.GetUtcNow();
            await Eventually.UntilAsync(
                () =>
                {
                    h.Clock.Advance(TimeSpan.FromSeconds(1));
                    return command.IsCompleted;
                },
                ct: Ct);
            (h.Clock.GetUtcNow() - began).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5));
            (await command).Message!.Key.ShouldBe(CommandNotDone.Interrupted, "it may have reached the system");
        }

        await stopping.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        (await Send()).Message!.Key.ShouldBe(CommandNotDone.NotGiven);
    }

    [Fact]
    public async Task IRT_U_059_Command_channel_not_connected_returns_ConnectionDown()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync();

        var configured = await h.Manager.ExecuteAsync(id, Command("d1", h.Clock.GetUtcNow().AddSeconds(5)), Ct);
        var unknown = await h.Manager.ExecuteAsync(ConnectionId.New(), Command("d1", h.Clock.GetUtcNow().AddSeconds(5)), Ct);
        var batch = await h.Manager.ExecuteBatchAsync(id, [Command("d1", h.Clock.GetUtcNow().AddSeconds(5)), Command("d2", h.Clock.GetUtcNow().AddSeconds(5))], Ct);

        configured.Failure.ShouldBe(FailureCategory.ConnectionDown);
        unknown.Failure.ShouldBe(FailureCategory.ConnectionDown);
        batch.ShouldAllBe(r => r.Failure == FailureCategory.ConnectionDown);
        h.Manager.SupportsBatch(id).ShouldBeFalse();
        h.Host.Created.ShouldBeEmpty();
    }

    [Fact]
    public async Task IRT_U_060_Command_channel_deadline_times_out_and_exception_faults()
    {
        await using var h = new ConnectionHarness();
        var calls = 0;
        h.Host.Configure = c => c.OnExecute = async (command, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                await new TaskCompletionSource().Task.WaitAsync(ct); // honours cancellation
            }

            throw new InvalidOperationException("connector bug");
        };
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);

        var timeout = h.Manager.ExecuteAsync(id, Command("d1", h.Clock.GetUtcNow().AddSeconds(5)), Ct).AsTask();
        await h.AdvanceUntilAsync(() => timeout.IsCompleted, TimeSpan.FromSeconds(1), "cancelled at the deadline");
        (await timeout).Failure.ShouldBe(FailureCategory.Timeout);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected, "a timeout is not a fault");

        var failed = await h.Manager.ExecuteAsync(id, Command("d1", h.Clock.GetUtcNow().AddSeconds(5)), Ct);
        failed.Failure.ShouldBe(FailureCategory.InternalError);
        (await h.WaitForAsync(id, ConnectionState.Faulted)).Reason!.Key.ShouldBe("irt.connection.faulted");
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        var counters = h.Manager.GetStatus(id).Counters;
        counters.CommandsFailed.ShouldBe(2);
        counters.CommandsSucceeded.ShouldBe(0);
    }

    internal static ConnectorCommand Command(string nativeId, DateTimeOffset deadline) => new(Guid.CreateVersion7(),
        new DeviceHandle(new DeviceKey("root", nativeId), "ac.door", "1.0.0", new Dictionary<string, WpValue>(), []), "doorLock.unlock",
        new Dictionary<string, WpValue>(), deadline, 1, CommandPriority.Normal);

    internal static Connection TestConnection(ConnectionId id, LocationId location) => new(id, LocalizedName.Of("t"), ConnectionHarness.Package,
        ConnectionHarness.Version, ConnectionHarness.ServerType, ConnectionHarness.Json("{}"), new Dictionary<string, SecretId>(), location, HostMode.InProcess,
        null, true, true, Connection.DefaultDescribeInterval, null, 1);

    private static string ConnectionColumnsText(Connection connection) =>
        connection.Settings.GetRawText() + Internal.Storage.ConnectionColumns.SecretsJson(connection.Secrets);

    private static string ConnectionColumnsState(ConnectionState state) => Internal.Storage.ConnectionColumns.StateText(state);

    private sealed record DeviceMapChangedEventArgsSnapshot(IReadOnlyList<string> Added, IReadOnlyList<string> Removed)
    {
        public bool Equals(DeviceMapChangedEventArgsSnapshot? other) =>
            other is not null && Added.SequenceEqual(other.Added) && Removed.SequenceEqual(other.Removed);

        public override int GetHashCode() => Added.Count;
    }

    [Fact]
    public async Task IRT_U_065_Manifest_silence_timeout_overrides_the_node_setting_per_connector_type()
    {
        await using var h = new ConnectionHarness();
        h.Host.Limits = new ConnectorLimitsDoc(SilenceTimeout: TimeSpan.FromMinutes(2));
        await h.StartedAsync();

        // The node setting is 30 minutes; the connector type says 2: the warning comes at about 2 minutes.
        await h.AdvanceUntilAsync(() => h.Logs.WithEventId(1862).Any(), TimeSpan.FromSeconds(10), "the silence is reported");
        var silence = (TimeSpan)h.Logs.WithEventId(1862).Single().Properties["Silence"]!;
        silence.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(2));
        silence.ShouldBeLessThan(TimeSpan.FromMinutes(2) + h.Options.WatchdogInterval + TimeSpan.FromSeconds(1));
        silence.ShouldBeLessThan(h.Options.SilenceTimeout);

        // A longer manifest limit holds the warning back past the node setting.
        await using var longer = new ConnectionHarness();
        longer.Host.Limits = new ConnectorLimitsDoc(SilenceTimeout: TimeSpan.FromHours(3));
        await longer.StartedAsync();
        await longer.AdvanceAsync(longer.Options.SilenceTimeout + TimeSpan.FromMinutes(5));
        await Task.Yield();
        longer.Logs.WithEventId(1862).ShouldBeEmpty("the type allows 3 hours of silence");
    }
}
