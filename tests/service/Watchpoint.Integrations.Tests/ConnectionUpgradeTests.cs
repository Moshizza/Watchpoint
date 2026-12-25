using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>Package upgrades of a connection: switch, trial, rollback (IRT §11, T4.09).</summary>
public sealed class ConnectionUpgradeTests
{
    private static readonly SemVersion _next = new(1, 5, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ConnectionSettingsSchema NextSchema { get; } = new(ConnectionHarness.ServerType, FakePackages.Schema.Settings,
        [new SecretFieldSchema("password", "password", true), new SecretFieldSchema("apiKey", "apiKey", true)], null);

    private static readonly Dictionary<string, string> _apiKey = new() { ["apiKey"] = "New-Key-value!" };

    internal static UpgradePhase? Phase(ConnectionHarness h, ConnectionId id) => Latest(h, id)?.Phase;

    private static UpgradeRun? Latest(ConnectionHarness h, ConnectionId id) => h.Repository.Latest(id);

    /// <summary>Offers 1.5.0, whose connector behaves as <paramref name="next"/> sets it up; 1.0.0 keeps the default.</summary>
    private static void Offer(ConnectionHarness h, Action<FakeConnector>? next = null)
    {
        h.Packages.Others[_next] = new OtherVersion(NextSchema)
        {
            Migrations = [new SettingsMigrationDoc(SemVersionRange.Parse("^1.0").Value, _next, [new SettingsPatchDoc("add", "/maxConcurrency", Value: ConnectionHarness.Json("5"))])],
        };
        h.Host.ConfigureFor = (connector, connection) =>
        {
            if (connection.PackageVersion == _next)
            {
                next?.Invoke(connector);
            }
        };
    }

    private static void NeverConnects(FakeConnector connector) => connector.OnStart = (_, _) => ValueTask.CompletedTask;

    private static Task EndsAsync(ConnectionHarness h, ConnectionId id, UpgradePhase phase) =>
        h.AdvanceUntilAsync(() => Phase(h, id) == phase, TimeSpan.FromSeconds(5), $"the upgrade ends {phase}");

    private static async Task StartAsync(ConnectionHarness h, ConnectionId id) =>
        (await h.Manager.StartUpgradeAsync(id, _next, _apiKey, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();

    [Fact]
    public async Task IRT_U_062_Upgrade_rolls_back_when_not_connected_within_window()
    {
        await using var h = new ConnectionHarness();
        var running = 0;
        var most = 0;
        h.Host.Configure = c =>
        {
            c.OnInitialize = _ =>
            {
                most = Math.Max(most, Interlocked.Increment(ref running));
                return ValueTask.FromResult(Kernel.Results.Result.Success());
            };
            c.OnStop = (_, _) =>
            {
                Interlocked.Decrement(ref running);
                return ValueTask.CompletedTask;
            };
        };
        var id = await h.StartedAsync();
        var before = h.Manager.Get(id).Value;
        await h.Repository.SetAsync(id, "cursor", [1], Ct);
        Offer(h, c => c.OnStart = async (connector, ct) =>
        {
            await connector.Context.Store.SetAsync("cursor", new byte[] { 2 }, ct);
            await connector.Context.Store.SetAsync("format", new byte[] { 3 }, ct);
        });

        await StartAsync(h, id);
        await EndsAsync(h, id, UpgradePhase.RolledBack);
        await h.WaitForAsync(id, ConnectionState.Connected, 2);

        var after = h.Manager.Get(id).Value;
        after.PackageVersion.ShouldBe(ConnectionHarness.Version);
        after.Settings.GetRawText().ShouldBe(before.Settings.GetRawText());
        after.Secrets.ShouldBe(before.Secrets);
        (await h.Repository.LoadAsync(id, Ct)).Select(e => (e.Key, e.Value.Single())).ShouldBe([("cursor", (byte)1)], "a version that never connected leaves no trace");
        most.ShouldBe(1, "never two versions at once");
        h.Host.Created.Count.ShouldBe(3);
        h.Host.Created.Take(2).ShouldAllBe(c => c.Disposed);
        var run = Latest(h, id)!;
        run.Reason!.Key.ShouldBe("irt.upgrade.notConnected");
        run.OldSettings.ShouldBeNull("the record keeps the settings only while it may need them");
        h.Vault.Count.ShouldBe(1, "the secret stored for the upgrade is deleted");
        h.Logs.WithEventId(1880).ShouldNotBeEmpty();
        h.Audit.Records.Select(r => r.Action.Value).ShouldContain("integrations.connectionUpgradeRolledBack");
        h.Manager.GetStatus(id).Upgrading.ShouldBeFalse();
    }

    [Fact]
    public async Task IRT_U_101_A_version_that_connected_keeps_its_cursors_and_is_rolled_back_when_it_drops()
    {
        await using var h = new ConnectionHarness();
        // The test connector keeps a one-byte cursor per format; one it cannot read makes it start from now and say so (INT §7.3).
        h.Host.Configure = c => c.OnStart = async (connector, ct) =>
        {
            var cursor = await connector.Context.Store.GetAsync("cursor", ct);
            var unreadable = cursor is [not 1];
            if (unreadable)
            {
                await connector.Context.Store.SetAsync("cursor", new byte[] { 1 }, ct);
            }

            connector.Context.Health.Report(Watchpoint.Integration.Abstractions.Context.ConnectionStatus.Connected,
                unreadable ? ConnectorMessage.Of("cursorGap") : null);
        };
        var id = await h.StartedAsync();
        await h.Repository.SetAsync(id, "cursor", [1], Ct);
        var storedBeforeCursorMoved = false;
        FakeConnector? trial = null;
        Offer(h, c =>
        {
            trial = c;
            c.OnStart = async (connector, ct) =>
            {
                connector.Context.Health.Report(Watchpoint.Integration.Abstractions.Context.ConnectionStatus.Connected);
                await connector.Context.Store.SetAsync("cursor", new byte[] { 2 }, ct);
                storedBeforeCursorMoved = Latest(h, id)!.Connected;
            };
        });

        await StartAsync(h, id);
        await h.WaitForAsync(id, ConnectionState.Connected, 2);
        await Eventually.UntilAsync(() => Latest(h, id)!.Connected, TestTimeouts.Default, "the connect is recorded", TimeSpan.FromMilliseconds(5), Ct);
        trial!.Context.Health.Report(Watchpoint.Integration.Abstractions.Context.ConnectionStatus.Disconnected);
        await EndsAsync(h, id, UpgradePhase.RolledBack);

        Latest(h, id)!.Reason!.Key.ShouldBe("irt.upgrade.connectionLost");
        h.Manager.Get(id).Value.PackageVersion.ShouldBe(ConnectionHarness.Version);
        storedBeforeCursorMoved.ShouldBeTrue("after a crash the record must already say it connected");
        await Eventually.UntilAsync(() => Latest(h, id)!.EventsMissingSince is not null, TestTimeouts.Default, "the gap is recorded", TimeSpan.FromMilliseconds(5), Ct);
        Latest(h, id)!.EventsMissingSince.ShouldBe(Latest(h, id)!.StartedAt);
        h.Logs.WithEventId(1885).ShouldNotBeEmpty();
        (await h.Repository.LoadAsync(id, Ct))["cursor"].ShouldBe(new byte[] { 1 }, "the older version wrote its own again: it did not rewind to read all");
    }

    [Fact]
    public async Task IRT_U_106_Upgrade_is_kept_once_the_new_version_stays_connected_and_imports_only_then()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        var oldSecrets = h.Manager.Get(id).Value.Secrets;
        Offer(h);

        await StartAsync(h, id);
        await h.WaitForAsync(id, ConnectionState.Connected, 2);
        h.Manager.GetStatus(id).Upgrading.ShouldBeTrue();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count >= 2, TestTimeouts.Default, "the trial reconciles", TimeSpan.FromMilliseconds(5), Ct);
        var trial = h.Registry.ReconciledSnapshot()[^1];
        trial.Report.IsComplete.ShouldBeFalse("a version on trial orphans nothing");
        trial.Options.AutoImportNew.ShouldBeFalse();
        Phase(h, id).ShouldBe(UpgradePhase.Canary, "connected is not yet stable");

        await EndsAsync(h, id, UpgradePhase.Upgraded);
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot()[^1].Options.AutoImportNew, TestTimeouts.Default, "the kept version imports",
            TimeSpan.FromMilliseconds(5), Ct);

        var after = h.Manager.Get(id).Value;
        after.PackageVersion.ShouldBe(_next);
        after.Settings.GetProperty("maxConcurrency").GetInt32().ShouldBe(5);
        after.Secrets.Keys.ShouldBe(["password", "apiKey"], ignoreOrder: true);
        after.Secrets["password"].ShouldBe(oldSecrets["password"]);
        var run = Latest(h, id)!;
        run.OldSettings.ShouldBeNull();
        run.OldSecrets.ShouldBeEmpty();
        h.Audit.Records.Select(r => r.Action.Value).ShouldBe(["integrations.connectionUpgradeStarted", "integrations.connectionUpgraded"]);
        h.Audit.Records.ShouldAllBe(r => !r.Details!.Value.GetRawText().Contains("New-Key", StringComparison.Ordinal));
        h.Logs.Entries.ShouldNotContain(e => e.ToString().Contains("New-Key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IRT_U_097_Commands_in_flight_end_before_the_old_version_stops_and_changes_are_refused()
    {
        await using var h = new ConnectionHarness();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = 0;
        h.Host.Configure = c => c.OnExecute = async (_, _) =>
        {
            Interlocked.Increment(ref executed);
            await release.Task;
            return ConnectorCommandResult.Succeeded();
        };
        var id = await h.CreateAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "root"), "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        Offer(h);
        Task<ConnectorCommandResult> Send() => h.Manager.ExecuteAsync(id, ConnectionRuntimeTests.Command("d1", h.Clock.GetUtcNow().AddMinutes(5)), Ct).AsTask();
        var command = Send();
        await Eventually.UntilAsync(() => Volatile.Read(ref executed) == 1, TestTimeouts.Default, "the command runs", TimeSpan.FromMilliseconds(5), Ct);

        await StartAsync(h, id);
        await h.WaitForAsync(id, ConnectionState.Stopping);
        h.Host.Created[0].StopCalls.ShouldBe(0, "the command in flight ends first");
        h.Manager.Get(id).Value.PackageVersion.ShouldBe(ConnectionHarness.Version);
        (await Send()).Failure.ShouldBe(FailureCategory.ConnectionDown, "nothing new reaches a version that is leaving");

        (await h.Manager.StopAsync(id, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeInProgress);
        (await h.Manager.RestartAsync(id, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeInProgress);
        (await h.Manager.DeleteAsync(id, false, ConnectionHarness.Ctx, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeInProgress);
        (await h.Manager.UpdateAsync(id, new ConnectionUpdate(AutoImport: false), h.Manager.Get(id).Value.Version, ConnectionHarness.Ctx, Ct))
            .Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeInProgress);
        h.Manager.IsRollbackTarget(ConnectionHarness.Package, ConnectionHarness.Version).ShouldBeTrue();
        h.Manager.IsInUse(ConnectionHarness.Package, _next).ShouldBeTrue();

        release.SetResult();
        (await command).Failure.ShouldBeNull();
        await EndsAsync(h, id, UpgradePhase.Upgraded);
        executed.ShouldBe(1, "sent once");
        h.Manager.IsRollbackTarget(ConnectionHarness.Package, ConnectionHarness.Version).ShouldBeFalse();
    }

    [Fact]
    public async Task IRT_U_098_An_upgrade_goes_on_after_a_restart_and_a_third_trial_start_rolls_back()
    {
        await using var first = new ConnectionHarness();
        var id = await first.StartedAsync();
        await first.Repository.SetAsync(id, "cursor", [1], Ct);
        Offer(first, c => c.OnStart = async (connector, ct) => await connector.Context.Store.SetAsync("cursor", new byte[] { 2 }, ct));
        await StartAsync(first, id);
        await first.AdvanceUntilAsync(() => Latest(first, id) is { Phase: UpgradePhase.Canary, Starts: 1 }, TimeSpan.FromSeconds(1), "on trial");
        await first.Manager.DisposeAsync();

        await using var second = new ConnectionHarness { Repository = first.Repository, Vault = first.Vault };
        Offer(second, NeverConnects);
        await second.Manager.ActivateAsync(Ct);
        await second.AdvanceUntilAsync(() => Latest(second, id) is { Starts: 2 }, TimeSpan.FromSeconds(1), "started again, counted");
        second.Host.Created.ShouldAllBe(c => second.Manager.Get(id).Value.PackageVersion == _next);
        await second.Manager.DisposeAsync();

        await using var third = new ConnectionHarness { Repository = first.Repository, Vault = first.Vault };
        Offer(third, NeverConnects);
        await third.Manager.ActivateAsync(Ct);
        await EndsAsync(third, id, UpgradePhase.RolledBack);
        await third.WaitForAsync(id, ConnectionState.Connected);
        Latest(third, id)!.Reason!.Key.ShouldBe("irt.upgrade.startedTooOften");
        (await third.Repository.LoadAsync(id, Ct))["cursor"].ShouldBe(new byte[] { 2 }, "after a restart it is not certain that it never connected");
        third.Host.Connections.ShouldAllBe(c => c.PackageVersion == ConnectionHarness.Version, "the version that took the node down is not started");
    }

    [Fact]
    public async Task IRT_U_100_A_version_that_does_not_stop_keeps_the_connection_on_it_and_needs_approval_is_refused()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        h.Host.Created[0].OnStop = (_, _) => new ValueTask(new TaskCompletionSource().Task);
        Offer(h);

        await StartAsync(h, id);
        await EndsAsync(h, id, UpgradePhase.RolledBack);
        await h.WaitForAsync(id, ConnectionState.Connected, 2);
        Latest(h, id)!.Reason!.Key.ShouldBe("irt.upgrade.oldVersionHung");
        h.Host.Connections.ShouldAllBe(c => c.PackageVersion == ConnectionHarness.Version, "the new version never ran");

        await using var guarded = new ConnectionHarness { Approval = new Required() };
        var other = await guarded.StartedAsync();
        Offer(guarded);
        (await guarded.Manager.StartUpgradeAsync(other, _next, _apiKey, ConnectionHarness.Ctx, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeApprovalRequired);
        guarded.Vault.Count.ShouldBe(1);
    }

    private sealed class Required : IUpgradeApproval
    {
        public bool RequiresApproval => true;
    }
}
