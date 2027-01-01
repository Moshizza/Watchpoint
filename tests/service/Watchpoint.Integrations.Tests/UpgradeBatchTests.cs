using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using ConnectionState = Watchpoint.Integrations.Contracts.ConnectionState;

namespace Watchpoint.Integrations.Tests;

/// <summary>Bulk upgrades and upgrades that need a second person (IRT §11, T4.09).</summary>
public sealed class UpgradeBatchTests
{
    private static readonly SemVersion _next = new(1, 5, 0);
    private static readonly ChangeContext _alice = new(UserId.New(), "test");
    private static readonly ChangeContext _bob = new(UserId.New(), "test");
    private static readonly Dictionary<string, string> _none = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A short trial window, which is also the pause between two connections.</summary>
    private static ConnectionHarness Harness(IUpgradePolicy? policy = null) => new(o =>
    {
        o.UpgradeHealthWindow = TimeSpan.FromSeconds(20);
        o.UpgradeStability = TimeSpan.FromSeconds(2);
    })
    { Policy = policy };

    private static void Offer(ConnectionHarness h, Action<FakeConnector, Connection>? next = null, ConnectionSettingsSchema? schema = null)
    {
        h.Packages.Others[_next] = new OtherVersion(schema);
        h.Host.ConfigureFor = (connector, connection) =>
        {
            if (connection.PackageVersion == _next)
            {
                next?.Invoke(connector, connection);
            }
        };
    }

    private static async Task<IReadOnlyList<ConnectionId>> ConnectionsAsync(ConnectionHarness h, params string[] names)
    {
        var ids = new List<ConnectionId>();
        foreach (var name in names)
        {
            ids.Add(await h.CreateAsync(name, startNow: false));
        }

        await h.Manager.ActivateAsync(Ct);
        foreach (var id in ids)
        {
            (await h.Manager.StartAsync(id, Ct)).IsSuccess.ShouldBeTrue();
            await Eventually.UntilAsync(() => h.Manager.GetStatus(id).State is ConnectionState.Connected or ConnectionState.Reconnecting, TestTimeouts.Default, "started",
                TimeSpan.FromMilliseconds(5), Ct);
        }

        return ids;
    }

    private static Task UntilAsync(ConnectionHarness h, Func<bool> condition, string because) =>
        h.AdvanceUntilAsync(condition, TimeSpan.FromMilliseconds(250), because);

    /// <summary>Waits for the end, whatever it is: a batch that ends otherwise says how and why at once.</summary>
    private static async Task EndsAsync(ConnectionHarness h, Guid batch, UpgradeBatchStatus status)
    {
        await UntilAsync(h, () => h.Repository.Batch(batch)!.FinishedAt is not null, $"the batch ends {status}");
        var ended = h.Repository.Batch(batch)!;
        ended.Status.ShouldBe(status, $"reason {ended.Reason?.Key ?? "none"}, stopped at {ended.StoppedAt}, items {string.Join(", ", ended.Items.Select(i => i.Status))}");
    }

    private static async Task<UpgradeBatch> CreateAsync(ConnectionHarness h, IReadOnlyList<ConnectionId> ids, ConnectionId? canary = null)
    {
        var created = await h.Manager.CreateBatchAsync(_next, ids, canary, _none, _alice, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? null : created.Error.Code.Value);
        return created.Value;
    }

    private static SemVersion VersionOf(ConnectionHarness h, ConnectionId id) => h.Manager.Get(id).Value.PackageVersion;

    [Fact]
    public async Task IRT_U_063_Bulk_upgrade_stops_at_first_failure()
    {
        await using var h = Harness();
        var ids = await ConnectionsAsync(h, "A", "B", "C");
        Offer(h, (c, connection) =>
        {
            if (connection.Name.Default == "B")
            {
                c.OnStart = (_, _) => throw new InvalidOperationException("boom");
            }
        });

        var batch = await CreateAsync(h, ids);
        await EndsAsync(h, batch.Id, UpgradeBatchStatus.Stopped);

        var ended = (await h.Manager.GetBatchAsync(batch.Id, Ct))!;
        ended.StoppedAt.ShouldBe(ids[1]);
        ended.Reason!.Key.ShouldBe("irt.upgrade.faulted");
        ended.Items.Select(i => i.Status).ShouldBe([UpgradeItemStatus.Upgraded, UpgradeItemStatus.Failed, UpgradeItemStatus.Pending]);
        ids.Select(i => VersionOf(h, i)).ShouldBe([_next, ConnectionHarness.Version, ConnectionHarness.Version], "those upgraded stay");
        (await h.Manager.GetUpgradeAsync(ids[2], Ct)).ShouldBeNull("never started");
        h.Logs.WithEventId(1886).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task IRT_U_116_The_canary_goes_first_the_next_waits_and_a_lost_connection_stops_the_batch()
    {
        await using var h = Harness();
        h.Host.ConfigureFor = (c, connection) =>
        {
            if (connection.Name.Default == "Down")
            {
                c.OnStart = (connector, _) =>
                {
                    connector.Context.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Disconnected);
                    return ValueTask.CompletedTask;
                };
            }
        };
        var ids = await ConnectionsAsync(h, "A", "B", "Down", "C");
        var (a, b, down, last) = (ids[0], ids[1], ids[2], ids[3]);
        var trials = new Dictionary<string, FakeConnector>();
        Offer(h, (c, connection) => trials[connection.Name.Default] = c);

        (await h.Manager.CreateBatchAsync(_next, ids, down, _none, _alice, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeCanaryNotConnected);
        var batch = await CreateAsync(h, [a, down, b, last], canary: b);
        batch.Items.Select(i => i.Connection).ShouldBe([b, a, down, last]);

        await UntilAsync(h, () => h.Repository.Batch(batch.Id)!.Items[0].Status == UpgradeItemStatus.Upgraded, "the canary is kept");
        var keptAt = h.Clock.GetUtcNow();
        await UntilAsync(h, () => h.Repository.Batch(batch.Id)!.Items[1].Status == UpgradeItemStatus.Running, "the second starts");
        (h.Clock.GetUtcNow() - keptAt).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(19), "the trial window passes first");

        // "Down" was down before: it comes up on the new version, then drops; that says nothing about the version.
        await UntilAsync(h, () => h.Repository.Batch(batch.Id)!.Items[2].Status == UpgradeItemStatus.Upgraded, "the third is kept");
        trials["Down"].Context.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Disconnected);
        await UntilAsync(h, () => h.Repository.Batch(batch.Id)!.Items[3].Status == UpgradeItemStatus.Running, "the batch goes on");
        await EndsAsync(h, batch.Id, UpgradeBatchStatus.Completed);

        var second = await CreateAsync(h, await ConnectionsAsync(h, "D", "E"));
        await UntilAsync(h, () => h.Repository.Batch(second.Id)!.Items[0].Status == UpgradeItemStatus.Upgraded, "D is kept");
        var first = second.Items[0].Connection;
        trials["D"].Context.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Disconnected);
        await EndsAsync(h, second.Id, UpgradeBatchStatus.Stopped);
        h.Repository.Batch(second.Id)!.StoppedAt.ShouldBe(first.Value);
        h.Repository.Batch(second.Id)!.Reason!.Key.ShouldBe("irt.upgrade.connectionLost");
        VersionOf(h, second.Items[1].Connection).ShouldBe(ConnectionHarness.Version);
    }

    [Fact]
    public async Task IRT_U_117_Where_approval_is_required_a_second_person_starts_the_upgrade()
    {
        var policy = new Policy { RequiresApproval = true };
        await using var h = Harness(policy);
        var ids = await ConnectionsAsync(h, "A", "B", "C");
        var schema = new ConnectionSettingsSchema(ConnectionHarness.ServerType, FakePackages.Schema.Settings,
            [new SecretFieldSchema("password", "password", true), new SecretFieldSchema("apiKey", "apiKey", true)], null);
        Offer(h, schema: schema);
        var key = new Dictionary<string, string> { ["apiKey"] = "Requested-Key!" };

        var request = (await h.Manager.CreateBatchAsync(_next, [ids[0]], null, key, _alice, Ct)).Value;
        request.Status.ShouldBe(UpgradeBatchStatus.AwaitingApproval);
        h.Vault.Count.ShouldBe(4);
        await h.Manager.StepBatchesAsync(Ct);
        (await h.Manager.GetUpgradeAsync(ids[0], Ct)).ShouldBeNull("nothing starts before the second person");

        (await h.Manager.ApproveBatchAsync(request.Id, _alice, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.ApprovalSelfForbidden);
        policy.Allows = (user, _, right) => user != _bob.Actor || right != UpgradeRight.Approve;
        (await h.Manager.ApproveBatchAsync(request.Id, _bob, Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        policy.Allows = (_, _, _) => true;
        (await h.Manager.ApproveBatchAsync(request.Id, _bob, Ct)).Value.ApprovedBy.ShouldBe(_bob.Actor);
        await EndsAsync(h, request.Id, UpgradeBatchStatus.Completed);
        VersionOf(h, ids[0]).ShouldBe(_next);
        h.Vault.Count.ShouldBe(4, "the secret went with the upgrade");
        h.Audit.Records.Select(r => r.Action.Value).ShouldContain("config.approvalRequested");
        h.Audit.Records.Select(r => r.Action.Value).ShouldContain("config.approved");

        var refused = (await h.Manager.CreateBatchAsync(_next, [ids[1]], null, key, _alice, Ct)).Value;
        (await h.Manager.RejectBatchAsync(refused.Id, "not today", _bob, Ct)).IsSuccess.ShouldBeTrue();
        (await h.Manager.ApproveBatchAsync(refused.Id, _bob, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeBatchNotOpen);
        h.Vault.Count.ShouldBe(4, "the secret of a refused request is deleted");
        h.Audit.Records.Single(r => r.Action.Value == "config.rejected").Reason.ShouldBe("not today");

        var late = (await h.Manager.CreateBatchAsync(_next, [ids[2]], null, key, _alice, Ct)).Value;
        await h.AdvanceAsync(TimeSpan.FromHours(24));
        (await h.Manager.ApproveBatchAsync(late.Id, _bob, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeBatchNotOpen);
        await EndsAsync(h, late.Id, UpgradeBatchStatus.Expired);
        await Eventually.UntilAsync(() => h.Vault.Count == 4, TestTimeouts.Default, "the secret is deleted", TimeSpan.FromMilliseconds(5), Ct);
        h.Logs.Entries.ShouldNotContain(e => e.ToString().Contains("Requested-Key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IRT_U_118_Rights_are_checked_for_each_connection_at_the_start_and_at_its_turn()
    {
        var policy = new Policy();
        await using var h = Harness(policy);
        var ids = await ConnectionsAsync(h, "A", "B");
        Offer(h);

        policy.Allows = (_, connection, _) => connection != ids[1];
        (await h.Manager.CreateBatchAsync(_next, ids, null, _none, _alice, Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        (await h.Manager.StartUpgradeAsync(ids[1], _next, _none, _alice, Ct)).Error.Code.Value.ShouldBe("common.forbidden");

        policy.Allows = (_, _, _) => true;
        var batch = await CreateAsync(h, ids);
        await UntilAsync(h, () => h.Repository.Batch(batch.Id)!.Items[0].Status == UpgradeItemStatus.Upgraded, "A is kept");
        policy.Allows = (_, _, _) => false;
        await EndsAsync(h, batch.Id, UpgradeBatchStatus.Stopped);
        h.Repository.Batch(batch.Id)!.Reason!.Key.ShouldBe("irt.upgrade.rightLost");
        h.Repository.Batch(batch.Id)!.StoppedAt.ShouldBe(ids[1].Value);
    }

    [Fact]
    public async Task IRT_U_119_One_refusal_starts_nothing_and_cancel_starts_no_further_one()
    {
        await using var h = Harness();
        var ids = await ConnectionsAsync(h, "A", "B");
        Offer(h);
        (await h.Manager.StopAsync(ids[1], Ct)).IsSuccess.ShouldBeTrue();

        (await h.Manager.CreateBatchAsync(_next, ids, null, _none, _alice, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.ConnectionNotRunning);
        (await h.Manager.CreateBatchAsync(_next, ids, null, new Dictionary<string, string> { ["password"] = "x" }, _alice, Ct)).Error.Code.Value
            .ShouldBe("common.validation.failed", "secrets are for one connection");
        (await h.Manager.ListBatchesAsync(null, Ct)).ShouldBeEmpty();
        (await h.Manager.GetUpgradeAsync(ids[0], Ct)).ShouldBeNull();

        (await h.Manager.StartAsync(ids[1], Ct)).IsSuccess.ShouldBeTrue();
        await Eventually.UntilAsync(() => h.Manager.GetStatus(ids[1]).State == ConnectionState.Connected, TestTimeouts.Default, "B is up",
            TimeSpan.FromMilliseconds(5), Ct);
        var batch = await CreateAsync(h, ids);
        await Eventually.UntilAsync(() => h.Repository.Batch(batch.Id)!.Items[0].Status == UpgradeItemStatus.Running, TestTimeouts.Default, "A is under way",
            TimeSpan.FromMilliseconds(5), Ct);
        (await h.Manager.CancelBatchAsync(batch.Id, _alice, Ct)).IsSuccess.ShouldBeTrue();
        await EndsAsync(h, batch.Id, UpgradeBatchStatus.Cancelled);
        VersionOf(h, ids[0]).ShouldBe(_next, "the one under way finishes");
        VersionOf(h, ids[1]).ShouldBe(ConnectionHarness.Version);
        (await h.Manager.CancelBatchAsync(batch.Id, _alice, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeBatchNotOpen);
    }

    /// <summary>The batch names its next upgrade before that upgrade is recorded; a cancellation stored in between is kept.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IRT_U_200_A_cancellation_between_naming_an_upgrade_and_recording_it_is_kept(bool refused)
    {
        await using var h = Harness();
        var ids = await ConnectionsAsync(h, "A", "B");
        Offer(h);
        Result? cancelled = null;

        // Nothing in here waits (the records are in memory), so the starter goes on only after the cancellation is stored.
        async Task CancelOnceNamedAsync()
        {
            if (cancelled is null && await h.Manager.ListBatchesAsync(null, Ct) is [{ Items: [{ Status: UpgradeItemStatus.Running }, ..] } batch])
            {
                h.Repository.Latest(ids[0]).ShouldBeNull("the upgrade is not recorded yet");
                cancelled = await h.Manager.CancelBatchAsync(batch.Id, _alice, Ct);
                if (refused)
                {
                    h.Packages.Others[_next] = new OtherVersion(State: PackageState.Disabled);
                }
            }
        }

        // The check of the upgrade itself asks about the version too: after the batch named it, before its record.
        var asked = Task.CompletedTask;
        h.Packages.Answered = version =>
        {
            if (version == _next && asked.IsCompletedSuccessfully)
            {
                asked = CancelOnceNamedAsync();
            }
        };

        var batch = await CreateAsync(h, ids);
        await UntilAsync(h, () => h.Repository.Batch(batch.Id)!.FinishedAt is not null, "the batch ends");

        await asked;
        cancelled.ShouldNotBeNull("cancelled in between").IsSuccess.ShouldBeTrue();
        await EndsAsync(h, batch.Id, refused ? UpgradeBatchStatus.Stopped : UpgradeBatchStatus.Cancelled);
        h.Repository.Batch(batch.Id)!.CancelRequested.ShouldBeTrue();
        VersionOf(h, ids[0]).ShouldBe(refused ? ConnectionHarness.Version : _next, "the one under way goes to its end");
        VersionOf(h, ids[1]).ShouldBe(ConnectionHarness.Version);
        (await h.Manager.GetUpgradeAsync(ids[1], Ct)).ShouldBeNull("no other one starts");
    }

    [Fact]
    public async Task IRT_U_124_Who_is_up_is_taken_when_an_approved_batch_starts()
    {
        var policy = new Policy { RequiresApproval = true };
        await using var h = Harness(policy);
        var links = new Dictionary<string, FakeConnector>();
        h.Host.ConfigureFor = (c, connection) => links[connection.Name.Default] = c;
        var ids = await ConnectionsAsync(h, "A", "B", "C");
        Offer(h);
        var request = await CreateAsync(h, ids);

        // While the request waits, the canary drops: the approval is refused and the request stays open.
        links["A"].Context.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Disconnected);
        await h.WaitForAsync(ids[0], ConnectionState.Reconnecting);
        (await h.Manager.ApproveBatchAsync(request.Id, _bob, Ct)).Error.Code.Value.ShouldBe(IntegrationErrors.UpgradeCanaryNotConnected);
        h.Repository.Batch(request.Id)!.Status.ShouldBe(UpgradeBatchStatus.AwaitingApproval);

        // Back; another one goes down before the approval, which therefore does not count it.
        links["A"].Context.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Connected);
        await h.WaitForAsync(ids[0], ConnectionState.Connected, 2);
        links["B"].Context.Health.Report(Integration.Abstractions.Context.ConnectionStatus.Disconnected);
        await h.WaitForAsync(ids[1], ConnectionState.Reconnecting);
        (await h.Manager.ApproveBatchAsync(request.Id, _bob, Ct)).IsSuccess.ShouldBeTrue();
        h.Repository.Batch(request.Id)!.Items.Select(i => i.WasConnected).ShouldBe([true, false, true]);
    }

    [Fact]
    public async Task IRT_U_122_One_package_is_upgraded_one_connection_at_a_time_whoever_asks()
    {
        await using var h = Harness();
        var ids = await ConnectionsAsync(h, "Single", "A", "B", "C");
        var most = 0;
        Offer(h, (_, _) => most = Math.Max(most, h.Repository.OpenUpgrades()));

        (await h.Manager.StartUpgradeAsync(ids[0], _next, _none, _alice, Ct)).IsSuccess.ShouldBeTrue();
        var first = await CreateAsync(h, [ids[1], ids[2]]);

        // The older batch leads: on a standing clock both would be requested at the same moment, and their random ids would decide.
        await h.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        var second = await CreateAsync(h, [ids[3]]);
        await EndsAsync(h, first.Id, UpgradeBatchStatus.Completed);
        h.Repository.Batch(second.Id)!.Items[0].Status.ShouldNotBe(UpgradeItemStatus.Upgraded, "the younger batch waits for the older one");
        await EndsAsync(h, second.Id, UpgradeBatchStatus.Completed);

        most.ShouldBe(1, "never two upgrades of the package side by side");
    }

    [Fact]
    public async Task IRT_U_123_A_batch_that_fails_to_move_does_not_stop_the_others()
    {
        var policy = new Policy { RequiresApproval = true };
        await using var h = Harness(policy);
        var ids = await ConnectionsAsync(h, "A", "B", "C");
        Offer(h);
        var broken = await CreateAsync(h, [ids[0], ids[1]]);
        var waiting = await CreateAsync(h, [ids[2]]);
        (await h.Manager.ApproveBatchAsync(broken.Id, _bob, Ct)).IsSuccess.ShouldBeTrue();
        await UntilAsync(h, () => h.Repository.Batch(broken.Id)!.Items[0].Status == UpgradeItemStatus.Upgraded, "the first of the batch is kept");
        policy.Allows = (_, _, _) => throw new InvalidOperationException("rights are away");

        // The running batch throws at its next turn; the request behind it still expires.
        await h.AdvanceAsync(TimeSpan.FromHours(24));

        await EndsAsync(h, waiting.Id, UpgradeBatchStatus.Expired);
        h.Logs.WithEventId(1887).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task IRT_U_129_The_changes_of_a_request_are_shown_as_checked_now_and_never_a_secret()
    {
        var policy = new Policy { RequiresApproval = true };
        await using var h = Harness(policy);
        var ids = await ConnectionsAsync(h, "A", "B");
        var schema = new ConnectionSettingsSchema(ConnectionHarness.ServerType, FakePackages.Schema.Settings,
            [new SecretFieldSchema("password", "password", true), new SecretFieldSchema("apiKey", "apiKey", true)], null);
        Offer(h, schema: schema);
        var key = new Dictionary<string, string> { ["apiKey"] = "Requested-Key!" };
        var request = (await h.Manager.CreateBatchAsync(_next, [ids[0]], null, key, _alice, Ct)).Value;

        var shown = (await h.Manager.GetChangesAsync(request.Id, _bob.Actor!.Value, Ct)).ShouldHaveSingleItem();
        shown.Connection.ShouldBe(ids[0]);
        shown.NewSecrets.ShouldBe(["apiKey"]);
        shown.Next!.Value.GetRawText().ShouldNotContain("Requested-Key");
        shown.ChangedSinceRequest.ShouldBeFalse();

        // Edited while the request waits: what is shown is what would be set now.
        var current = h.Manager.Get(ids[0]).Value;
        (await h.Manager.UpdateAsync(ids[0], new ConnectionUpdate(Settings: ConnectionHarness.Json("""{ "host": "moved.local", "port": 443 }""")), current.Version,
            ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();
        shown = (await h.Manager.GetChangesAsync(request.Id, _bob.Actor!.Value, Ct)).ShouldHaveSingleItem();
        shown.Next!.Value.GetProperty("host").GetString().ShouldBe("moved.local");
        shown.ChangedSinceRequest.ShouldBeTrue();

        policy.Allows = (_, _, right) => right == UpgradeRight.Start;
        (await h.Manager.GetChangesAsync(request.Id, _bob.Actor!.Value, Ct)).ShouldBeEmpty("neither to view nor to approve");
    }

    internal sealed class Policy : IUpgradePolicy
    {
        public bool RequiresApproval { get; set; }

        public Func<UserId, ConnectionId, UpgradeRight, bool> Allows { get; set; } = (_, _, _) => true;

        public ValueTask<bool> IsAllowedAsync(UserId user, ConnectionId connection, UpgradeRight right, CancellationToken ct) =>
            ValueTask.FromResult(Allows(user, connection, right));
    }
}
